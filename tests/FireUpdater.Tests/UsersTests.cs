namespace FireUpdater.Tests;

public sealed class UsersTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    /// <summary>Signs in at the server the way a program would.</summary>
    private Task<string> SignIn(PrivateServer server, string user, string password) =>
        WorkerProcess.Run<string>(new WorkerRequest(WorkerTask.ServerVersion, "5.0", server.Host, user, password), _folder.Path, null, TestFolder.Cancel);

    private async Task<string> OldAccounts()
    {
        using var old = new PrivateServer("Firebird-2.5.9");
        old.RunHere("bin/gsec.exe", "-database", $"{old.Host}:{old.PathOf("security2.fdb")}", "-user", "SYSDBA", "-password", PrivateServer.Password, "-add", "MARIA", "-pw", "secreto1", "-fname", "O'Hara");
        var copy = _folder.File("security2.fdb");
        await using (var from = new FileStream(old.PathOf("security2.fdb"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        await using (var to = File.Create(copy))
            await from.CopyToAsync(to, TestFolder.Cancel);
        return copy;
    }

    private Task<Accounts> Read(string source, string? password = null) => UserScript.Read(Location.Parse(source), password is null ? null : "SYSDBA", password, _folder, TestFolder.Cancel);

    [Fact]
    public async Task Old_accounts_get_new_passwords_on_the_new_server()
    {
        var script = UserScript.Write(await Read(await OldAccounts()), keepPasswords: false);
        using var server = new PrivateServer("Firebird-5.0");
        await File.WriteAllTextAsync(server.PathOf("users.sql"), $"create database '{server.Host}:{server.PathOf("any.fdb")}' user 'SYSDBA' password '{PrivateServer.Password}';\n{script}", TestFolder.Cancel);
        server.RunHere("isql.exe", "-q", "-bail", "-i", "users.sql");

        var password = System.Text.RegularExpressions.Regex.Match(script, "\"MARIA\" password '(\\w+)'").Groups[1].Value;
        Assert.Equal(16, password.Length);
        Assert.Contains("5.0", await SignIn(server, "MARIA", password));
        await Assert.ThrowsAsync<FirebirdException>(() => SignIn(server, "MARIA", "secreto1"));
        Assert.DoesNotContain("create or alter user \"SYSDBA\"", script);
    }

    [Fact]
    public async Task Old_accounts_can_keep_their_passwords()
    {
        var script = UserScript.Write(await Read(await OldAccounts()), keepPasswords: true);

        using var server = new PrivateServer("Firebird-5.0", users: script);

        Assert.Contains("5.0", await SignIn(server, "MARIA", "secreto1"));
        await Assert.ThrowsAsync<FirebirdException>(() => SignIn(server, "MARIA", "secreto2"));
    }

    [Fact]
    public async Task Accounts_from_3_0_keep_their_passwords_with_the_new_method()
    {
        string copy;
        using (var old = new PrivateServer("Firebird-3.0", users: "create user \"José\" password 'Contraseña' using plugin Srp grant admin role;\ncommit;\n"))
            copy = await CopyWhenFree(old.PathOf("security3.fdb"));
        var users = await Read(copy);
        Assert.True(users.Users.Single(user => user.Name == "José").Admin);

        using var server = new PrivateServer("Firebird-5.0", users: UserScript.Write(users, keepPasswords: true));

        Assert.Contains("5.0", await SignIn(server, "\"José\"", "Contraseña"));
    }

    private const string Everything = """
        create user "José" password 'abc' firstname 'Pepe' lastname 'O''Hara' using plugin Srp tags (city = 'París', "lower key" = 'it''s');
        comment on user "José" using plugin Srp is 'sells ''things''';
        create user GONE password 'abc' using plugin Srp;
        alter user GONE inactive using plugin Srp;
        create user BOSS password 'abc' using plugin Srp grant admin role;
        create user OLDWAY password 'abc' using plugin Legacy_UserManager;
        create user TWICE password 'abc' using plugin Legacy_UserManager;
        create user TWICE password 'abc' firstname 'New way' using plugin Srp;
        create user "a""b; c'd" password 'abc' using plugin Srp;
        create user "Иван" password 'abc' lastname 'Петров' using plugin Srp;
        grant create database to user "José";
        grant create database to role RDB$ADMIN;
        create role MAKERS;
        grant create database to role MAKERS;
        create global mapping M1 using plugin Srp from user "José" to user OTHER;
        create global mapping "M 2" using any plugin from any user to user;
        create global mapping M3 using * from user X to role RDB$ADMIN;
        create global mapping M4 using plugin Srp in "x.db" from "Predefined_Group" "A B" to role CHOSEN;
        create global mapping M5 using any plugin serverwide from any user to user GUEST;
        create global mapping M6 using mapping from user ANOTHER to user OTHER;
        commit;

        """;

    /// <summary>The new server gives the same accounts as the old one, whichever way they were read.</summary>
    [Theory]
    [InlineData("3.0", true), InlineData("3.0", false), InlineData("4.0", true), InlineData("4.0", false)]
    public async Task Everything_about_accounts_arrives(string version, bool fromServer)
    {
        Accounts before;
        using (var old = new PrivateServer($"Firebird-{version}.", users: Everything))
        {
            await _folder.Sql("5.0", _folder.File("any.fdb"), "create table t (id integer);", create: "");
            old.RunHere("isql.exe", "-q", "-bail", "-i", await Script($"create database '{old.Host}:{old.PathOf("any.fdb")}' user 'SYSDBA' password '{PrivateServer.Password}';\n"));
            before = fromServer ? await Read($"{old.Host}:{old.PathOf("any.fdb")}", PrivateServer.Password) : await Read(await CopyWhenFree(old.PathOf($"security{version[0]}.fdb")));
        }
        var jose = before.Users.Single(user => user.Name == "José");
        Assert.Equal(("Pepe", "O'Hara", "sells 'things'", "París", "it's"), (jose.First, jose.Last, jose.Comment, jose.Attributes["CITY"], jose.Attributes["lower key"]));
        Assert.Equal(["BOSS", "GONE", "José", "OLDWAY", "SYSDBA", "TWICE", "a\"b; c'd", "Иван"], before.Users.Select(user => user.Name).Order(StringComparer.Ordinal));
        Assert.Equal(9, before.Others.Count);

        // As the script says: with new passwords in any database, or with the old ones in the security database.
        var script = UserScript.Write(before, keepPasswords: !fromServer);
        // An account for each login method can have a password for each.
        Assert.Equal("New way", before.Users.Single(user => user.Name == "TWICE").First);
        Assert.Equal(fromServer ? 1 : 2, script.Split('\n').Count(line => line.StartsWith("create or alter user \"TWICE\"", StringComparison.Ordinal)));
        using var server = new PrivateServer("Firebird-5.0", users: fromServer ? "" : script);
        server.RunHere("isql.exe", "-q", "-bail", "-ch", "UTF8", "-i", await Script($"create database '{server.Host}:{server.PathOf("any.fdb")}' user 'SYSDBA' password '{PrivateServer.Password}';\n{(fromServer ? script : "")}"));
        var after = await Read($"{server.Host}:{server.PathOf("any.fdb")}", PrivateServer.Password);

        static string Text(DatabaseUser user) => $"{user.Name}|{user.First}|{user.Middle}|{user.Last}|{user.Admin}|{user.Active}|{user.Comment}|{string.Join(",", user.Attributes.OrderBy(pair => pair.Key, StringComparer.Ordinal))}";
        static IEnumerable<string> Texts(Accounts accounts) => accounts.Users.Where(user => user.Name != "SYSDBA").Select(Text); // the script leaves it out
        Assert.Equal(Texts(before), Texts(after));
        Assert.Equal(before.Others.Where(statement => !statement.StartsWith("--", StringComparison.Ordinal)).Order(), after.Others.Order());
    }

    private async Task<string> Script(string sql)
    {
        await File.WriteAllTextAsync(_folder.File("script.sql"), sql, TestFolder.Cancel);
        return _folder.File("script.sql");
    }

    [Fact]
    public void Aliases_and_settings_are_brought_along()
    {
        File.WriteAllText(_folder.File("aliases.conf"), $"# dummy = c:\\x.fdb\r\n\r\nsales = {_folder.File("sales.fdb")}\r\nold stock=D:\\data\\stock.fdb\r\nplugin = D:\\Engine12\\s.fdb\r\n");
        File.WriteAllText(_folder.File("sales.fb50.fdb"), "");
        File.WriteAllText(_folder.File("firebird.conf"), "#RemoteServicePort = 3050\nProviders = Remote, Engine12, Loopback\nDefaultDbCachePages = 4096\n  LegacyHash = 0\nRemotePipeName = x\nExternalFileAccess = Restrict D:\\ext\n");

        var text = ServerSettings.Write(_folder.Path, Engine.V50).Split('\n').Select(line => line.TrimEnd()).ToArray();
        Assert.Contains($"sales = {_folder.File("sales.fb50.fdb")}", text); // the upgraded file is there
        Assert.Contains(@"old stock=D:\data\stock.fdb", text);
        Assert.Contains("DefaultDbCachePages = 4096", text);
        Assert.Contains(@"ExternalFileAccess = Restrict D:\ext", text);
        Assert.Contains("# LegacyHash = 0   (Firebird 3.0 no longer has this)", text);
        Assert.Contains("# RemotePipeName = x   (Firebird 5.0 no longer has this)", text);
        Assert.Contains(@"plugin = D:\Engine12\s.fdb", text); // a folder that is only called like the engine
        Assert.Contains("Providers = Remote, Engine13, Loopback", text);
        Assert.DoesNotContain(text, line => line.Contains("dummy") || line.Contains("RemoteServicePort"));
        Assert.Contains("RemotePipeName = x", ServerSettings.Write(_folder.Path, Engine.V40).Split('\n').Select(line => line.TrimEnd()));
    }

    /// <summary>From 3.0 on an entry can have settings of its own in braces, and some entries come with every Firebird.</summary>
    [Fact]
    public void Settings_of_one_database_stay_with_it()
    {
        File.WriteAllText(_folder.File("databases.conf"), "employee = $(dir_sampleDb)/employee.fdb\nsecurity.db = $(dir_secDb)/security3.fdb\n{\n\tRemoteAccess = false\n}\nsales = D:\\s.fdb\n{\n\tDefaultDbCachePages = 99\n}\nlast = D:\\l.fdb\n");
        var text = ServerSettings.Write(_folder.Path, Engine.V50).ReplaceLineEndings("\n");
        Assert.Contains("sales = D:\\s.fdb\n{\n\tDefaultDbCachePages = 99\n}\nlast = D:\\l.fdb\n", text);
        Assert.DoesNotContain("RemoteAccess", text);
        Assert.DoesNotContain("employee", text);
    }

    /// <summary>The worst that can come along: every setting that the old firebird.conf explains, no longer behind a #.</summary>
    [Theory]
    [InlineData("Firebird-2.5.9", "Firebird-3.0", "3.0"), InlineData("Firebird-2.5.9", "Firebird-5.0", "5.0"), InlineData("Firebird-3.0", "Firebird-4.0", "4.0")]
    [InlineData("Firebird-3.0", "Firebird-5.0", "5.0"), InlineData("Firebird-4.0", "Firebird-5.0", "5.0")]
    public async Task The_new_server_works_with_the_settings_of_the_old_one(string oldKit, string newKit, string version)
    {
        var archive = Directory.EnumerateFiles(Path.Combine(PrivateServer.Root(), "third_party", "download"), oldKit + "*.zip").Where(file => !file.Contains("embed")).Order().Last();
        using (var zip = System.IO.Compression.ZipFile.OpenRead(archive))
        using (var reader = new StreamReader(zip.GetEntry("firebird.conf")!.Open()))
        {
            var lines = (await reader.ReadToEndAsync(TestFolder.Cancel)).Split('\n').Select(line => line.Trim());
            await File.WriteAllLinesAsync(_folder.File("firebird.conf"), lines.Where(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"^#\w+\s*=")).Select(line => line[1..]), TestFolder.Cancel);
        }
        string[] own = ["RemoteServicePort", "RemoteBindAddress", "RemoteServiceName", "IpcName", "RemotePipeName", "ServerMode"]; // of the test
        var settings = ServerSettings.Write(_folder.Path, Engine.ForTarget(version)).Split('\n').Where(line => !own.Any(name => line.StartsWith(name, StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.True(settings.Count > 20);
        TestContext.Current.TestOutputHelper!.WriteLine(string.Join("\n", settings));

        using var server = new PrivateServer(newKit, access: string.Join("\n", settings) + "\n");

        var result = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb20-clean"), version) with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password });
        Assert.True(result.Verified, UpgradeTests.Describe(result));
    }

    [Theory]
    [InlineData("2.0.7"), InlineData("2.1.7"), InlineData("2.5.9")]
    public async Task A_running_2_x_server_lists_its_accounts(string version)
    {
        using var old = new PrivateServer($"Firebird-{version}");
        for (var i = 0; i < 4; i++)
            old.RunHere("bin/gsec.exe", ["-database", $"{old.Host}:{old.PathOf("security2.fdb")}", "-user", "SYSDBA", "-password", PrivateServer.Password, "-add", $"USER{i}", "-pw", "secreto1", "-fname", $"First {i}", "-lname", "O'Hara",
                .. i == 2 && version == "2.5.9" ? new[] { "-admin", "yes" } : []]); // older ones have no administrators besides SYSDBA

        var accounts = await Read($"{old.Host}:any", PrivateServer.Password);

        Assert.Equal(["SYSDBA", "USER0", "USER1", "USER2", "USER3"], accounts.Users.Select(user => user.Name).Order());
        var second = accounts.Users.Single(user => user.Name == "USER2");
        Assert.Equal(("First 2", "O'Hara", version == "2.5.9"), (second.First, second.Last, second.Admin));
        Assert.False(accounts.Users.Single(user => user.Name == "USER1").Admin);
    }

    private async Task<string> CopyWhenFree(string file)
    {
        var copy = _folder.File(Path.GetFileName(file));
        await using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await using var to = File.Create(copy);
        await from.CopyToAsync(to, TestFolder.Cancel);
        return copy;
    }
}
