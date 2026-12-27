using System.Net;
using System.Net.Sockets;

namespace FireUpdater.Tests;

/// <summary>Sources and results on real servers.</summary>
public sealed class ServerTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static UpgradeOptions From(PrivateServer server, string name, string target = "5.0") =>
        new(new Location(server.Host, server.PathOf(name)), Engine.ForTarget(target)) { User = "SYSDBA", Password = PrivateServer.Password };

    [Theory]
    [InlineData("Firebird-2.0.7"), InlineData("Firebird-2.1.7"), InlineData("Firebird-2.5.9")]
    public async Task A_database_on_an_old_server_becomes_a_local_file(string kit)
    {
        using var server = new PrivateServer(kit);
        File.Copy(_folder.Fixture("fb20-clean"), server.PathOf("sales.fdb"));

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(kit[9..12], result.SourceVersion);
        Assert.Equal("5.0", HeaderPage.Read(_folder.File("sales.fb50.fdb")).Version);
    }

    /// <summary>An upgrade of hours makes many connections, and one bad moment of a network must not end it.</summary>
    [Theory]
    [InlineData("Firebird-2.5.9"), InlineData("Firebird-5.0")]
    public async Task A_connection_that_is_lost_while_it_is_made_is_tried_once_more(string kit)
    {
        using var server = new PrivateServer(kit);
        var engine = kit[9..12];
        await _folder.Sql(engine, server.PathOf("a.fdb"), "create table t (id integer);", create: "");

        async Task<string> Ask(WorkerTask task, int lost)
        {
            using var relay = Relay(int.Parse(server.Host.Split('/')[1]), lost);
            var host = $"127.0.0.1/{((IPEndPoint)relay.LocalEndpoint).Port}";
            var request = new WorkerRequest(task, engine, task == WorkerTask.Rows ? $"{host}:{server.PathOf("a.fdb")}" : host, "SYSDBA", PrivateServer.Password) { Lines = ["select 'there' from rdb$database"] };
            return task == WorkerTask.Rows
                ? (await WorkerProcess.Run<List<string[]>>(request, _folder.Path, null, TestFolder.Cancel))[0][0]
                : await WorkerProcess.Run<string>(request, _folder.Path, null, TestFolder.Cancel);
        }

        Assert.Equal("there", await Ask(WorkerTask.Rows, lost: 1));
        Assert.Contains(engine, await Ask(WorkerTask.ServerVersion, lost: 1));
        foreach (var task in new[] { WorkerTask.Rows, WorkerTask.ServerVersion })
            Assert.StartsWith("The server may have stopped", (await Assert.ThrowsAsync<FirebirdException>(() => Ask(task, lost: int.MaxValue))).Advice);
    }

    /// <summary>Passes everything on to a server, except the first connections, which it drops.</summary>
    private static TcpListener Relay(int port, int lost)
    {
        var relay = new TcpListener(IPAddress.Loopback, 0);
        relay.Start();
        _ = Accept();
        return relay;

        async Task Accept()
        {
            for (var number = 1; ; number++)
            {
                var client = await relay.AcceptTcpClientAsync(TestFolder.Cancel);
                if (number <= lost) client.Dispose();
                else _ = Pass(client);
            }
        }
        async Task Pass(TcpClient client)
        {
            using var _ = client;
            using var server = new TcpClient();
            await server.ConnectAsync(IPAddress.Loopback, port, TestFolder.Cancel);
            await Task.WhenAny(client.GetStream().CopyToAsync(server.GetStream(), TestFolder.Cancel), server.GetStream().CopyToAsync(client.GetStream(), TestFolder.Cancel));
        }
    }

    /// <summary>A server has an ICU library of its own, and only its administrator may change the original.</summary>
    [Theory]
    [InlineData("Firebird-2.5.9"), InlineData("Firebird-3.0")]
    public async Task Collations_that_the_server_itself_cannot_use_are_not_called_damage(string kit)
    {
        using var server = new PrivateServer(kit);
        await CharsetTests.ForeignIcu(_folder, kit[9..12], server.PathOf("sales.fdb"));
        var options = From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) };

        var result = await _folder.Upgrade(options);

        Assert.Null(result.Output);
        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Contains("belong to another version of the ICU library", problem.Title);
        Assert.Contains("UNICODE_CI", problem.Items);
        Assert.Contains("gfix -icu", problem.Advice);
        var error = await Assert.ThrowsAsync<UserException>(() => Verifier.Run(options.Source, options.Source, options with { TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password }, _folder, TestFolder.Cancel));
        Assert.Contains("ICU library", error.Message);
        // Nothing was adapted there, and no trigger ran.
        Assert.Equal(["1", "1"], await _folder.Values(kit[9..12], server.PathOf("sales.fdb"), ["select count(*) from connected", $"select count(*) from rdb$collations where rdb$collation_name = 'UNICODE_CI' and rdb$specific_attributes containing '{(kit[9] == '2' ? "49.192" : "58.0.6.48")}'"]));
    }

    /// <summary>
    /// The old server has the library or plug-in, so everything can be read there. The result could not be compared, and the
    /// run would end with a database that is called different.
    /// </summary>
    [Theory]
    [InlineData("Firebird-2.5.9"), InlineData("Firebird-3.0")]
    public async Task What_only_the_old_server_can_calculate_is_named_beforehand(string kit)
    {
        using var server = new PrivateServer(kit);
        var isOld = kit == "Firebird-2.5.9";
        if (isOld) File.Copy(server.PathOf("UDF/ib_udf.dll"), server.PathOf("UDF/vendor.dll"));
        await File.WriteAllTextAsync(server.PathOf("make.sql"), $"create database '{server.Host}:{server.PathOf("sales.fdb")}' user 'SYSDBA' password '{PrivateServer.Password}';\n" + (isOld
            ? "declare external function f cstring(100) returns integer by value entry_point 'IB_UDF_strlen' module_name 'vendor'; create table t (id integer, n computed by (f(id)));"
            : "create function f (a integer, b integer, c integer) returns integer external name 'udrcpp_example!sum_args' engine udr; create table t (id integer, n computed by (f(id, id, id)));")
            + "\ninsert into t (id) values (1);\ncommit;\n", TestFolder.Cancel);
        server.RunHere(isOld ? Path.Combine("bin", "isql.exe") : "isql.exe", "-q", "-bail", "-i", "make.sql");

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.Null(result.Output);
        Assert.Equal(1, result.Rows);
        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Equal(isOld ? "T.N calls F (vendor)" : "T.N calls F (UDR: udrcpp_example!sum_args)", Assert.Single(problem.Items));
    }

    /// <summary>Its files and backups can be read, and its accounts through the server only.</summary>
    [Fact]
    public async Task A_1_5_server_says_what_to_do_instead()
    {
        using var server = new PrivateServer("Firebird-1.5.6");
        File.Copy(_folder.Fixture("fb15-old"), server.PathOf("old.fdb"));
        server.RunHere(Path.Combine("bin", "gsec.exe"), "-database", $"{server.Host}:{server.PathOf("security.fdb")}", "-user", "SYSDBA", "-password", PrivateServer.Password, "-add", "ANN", "-pw", "secret");
        var options = From(server, "old.fdb");

        foreach (var run in new Func<Task>[] { () => _folder.Check(options), () => Verifier.Run(options.Source, options.Source, options, _folder, TestFolder.Cancel) })
        {
            var error = await Assert.ThrowsAsync<UserException>(run);
            Assert.Contains("cannot read a Firebird 1.5 database through its server", error.Message);
            Assert.Contains("Copy the database file from the server", error.Advice);
        }

        var accounts = await UserScript.Read(options.Source, "SYSDBA", PrivateServer.Password, _folder, TestFolder.Cancel);
        Assert.Contains(accounts.Users, user => user.Name == "ANN");
        File.Copy(server.PathOf("security.fdb"), _folder.File("security.fdb"));
        var file = await Assert.ThrowsAsync<UserException>(() => UserScript.Read(new Location(null, _folder.File("security.fdb")), null, null, _folder, TestFolder.Cancel));
        Assert.Contains("Start the old server", file.Advice);
    }

    [Fact]
    public async Task A_2_0_server_upgrades_to_a_5_0_server_and_a_change_during_the_run_is_noticed()
    {
        using var old = new PrivateServer("Firebird-2.0.7");
        using var server = new PrivateServer("Firebird-5.0");
        File.Copy(_folder.Fixture("fb20-clean"), old.PathOf("sales.fdb"));
        var options = From(old, "sales.fdb") with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password };

        var quiet = await _folder.Upgrade(options);
        Assert.True(quiet.Verified, UpgradeTests.Describe(quiet));

        var busy = await new Upgrader(options with { Output = new Location(server.Host, server.PathOf("busy.fdb")) }, _folder)
        {
            // After the source was read and before it is backed up.
            Confirm = _ => { ChangeOn(old, "sales.fdb").GetAwaiter().GetResult(); return true; },
        }.Upgrade(TestFolder.Cancel);
        Assert.False(busy.Verified);
        Assert.StartsWith("was changed by others during the run: Table ADDED_MEANWHILE", Assert.Single(busy.Differences, difference => difference.What == "The original").Detail);
    }

    private Task ChangeOn(PrivateServer server, string name) => RunOn(server, name, "create table added_meanwhile (id integer);");

    private async Task RunOn(PrivateServer server, string name, string sql)
    {
        await File.WriteAllTextAsync(_folder.File("change.sql"), sql + "\ncommit;\n", TestFolder.Cancel);
        var result = await Tool.Run(new Engine("2.5"), "isql", ["-q", "-bail", "-i", "change.sql", $"{server.Host}:{server.PathOf(name)}"], _folder.Path, "SYSDBA", PrivateServer.Password, null, TestFolder.Cancel);
        Assert.True(result.ExitCode == 0, string.Join("\n", result.Output));
    }

    [Theory]
    [InlineData("Firebird-2.5.9", "Classic"), InlineData("Firebird-2.5.9", "SuperClassic"), InlineData("Firebird-3.0", "Classic"), InlineData("Firebird-4.0", "SuperClassic")]
    public async Task Every_kind_of_server_is_a_source_and_a_target(string kit, string mode)
    {
        using var old = new PrivateServer(kit, mode: mode);
        using var server = new PrivateServer("Firebird-5.0", mode: mode);
        var version = kit[9..12];
        await _folder.Sql(version, _folder.File("source.fdb"), $"create table many (id integer not null primary key, v varchar(200)); commit; set term ^; execute block as declare i integer = 0; begin while (i < 30000) do begin insert into many values (:i, 'text ' || :i); i = i + 1; end end^ set term ;^ commit; {SampleDatabases.Entangled(_folder.File("source.fdb"))}", create: "default character set utf8");
        File.Copy(_folder.File("source.fdb"), old.PathOf("sales.fdb"));

        var result = await _folder.Upgrade(From(old, "sales.fdb") with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.True(result.Rows >= 30000);
    }

    [Theory]
    [InlineData("Firebird-2.0.7", "aliases.conf"), InlineData("Firebird-2.5.9", "aliases.conf"), InlineData("Firebird-4.0", "databases.conf")]
    public async Task An_alias_is_as_good_as_a_path(string kit, string names)
    {
        using var old = new PrivateServer(kit);
        using var server = new PrivateServer("Firebird-5.0");
        if (kit == "Firebird-4.0") await _folder.Sql("4.0", old.PathOf("s.fdb"), "create table t (id integer not null primary key); insert into t values (1);", create: "");
        else File.Copy(_folder.Fixture("fb20-clean"), old.PathOf("s.fdb"));
        await File.AppendAllTextAsync(old.PathOf(names), $"\nsales = {old.PathOf("s.fdb")}\n", TestFolder.Cancel);
        await File.AppendAllTextAsync(server.PathOf("databases.conf"), $"\nfresh = {server.PathOf("f.fdb")}\n", TestFolder.Cancel);
        var options = new UpgradeOptions(Location.Parse($"{old.Host}:sales"), Engine.V50) { User = "SYSDBA", Password = PrivateServer.Password, TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password };

        foreach (var output in new[] { new Location(server.Host, "fresh"), new Location(null, _folder.File("sales.fb50.fdb")) })
        {
            var result = await _folder.Upgrade(options with { Output = output });
            Assert.True(result.Verified, UpgradeTests.Describe(result));
        }

        Assert.True(File.Exists(server.PathOf("f.fdb")));
        await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(options with { Output = new Location(server.Host, "fresh") }));
        Assert.DoesNotContain(await Verifier.Run(options.Source, new Location(server.Host, "fresh"), options, _folder, TestFolder.Cancel), difference => difference.Severity == Severity.Error);
    }

    /// <summary>Every way to sign in that a server can insist on, with and without encryption.</summary>
    [Theory]
    [InlineData("Firebird-3.0", "Srp", "Required"), InlineData("Firebird-3.0", "Legacy_Auth", "Disabled"), InlineData("Firebird-3.0", "Srp512", "Required")]
    [InlineData("Firebird-5.0", "Srp256", "Required"), InlineData("Firebird-5.0", "Srp224", "Enabled"), InlineData("Firebird-5.0", "Srp384", "Disabled"), InlineData("Firebird-5.0", "Srp512", "Required"), InlineData("Firebird-5.0", "Legacy_Auth", "Enabled")]
    public async Task Every_way_to_sign_in_works(string kit, string login, string encryption)
    {
        using var server = new PrivateServer(kit, access: $"AuthServer = {login}\nUserManager = Srp, Legacy_UserManager\nWireCrypt = {encryption}\n");
        if (kit == "Firebird-5.0")
        {
            var there = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb20-clean")) with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password });
            Assert.True(there.Verified, UpgradeTests.Describe(there));
            return;
        }
        await _folder.Sql("3.0", server.PathOf("sales.fdb"), "create table t (id integer not null primary key); insert into t values (1);", create: "");
        var here = await _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });
        Assert.True(here.Verified, UpgradeTests.Describe(here));
    }

    [Fact]
    public async Task A_server_that_allows_no_known_way_to_sign_in_is_explained()
    {
        using var server = new PrivateServer("Firebird-5.0", access: "AuthServer = Win_Sspi\nUserManager = Srp\nWireCrypt = Enabled\n");
        var error = await Assert.ThrowsAsync<FirebirdException>(() => _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) }));
        Assert.Contains("add Srp256 to AuthServer", error.Advice);
    }

    /// <summary>With the sample plug-in that comes with 5.0. It hides nothing from anyone, but the engine treats it as any other.</summary>
    [Fact]
    public async Task An_encrypted_database_is_read_through_its_server()
    {
        using var server = new PrivateServer("Firebird-4.0");
        using (var kit = System.IO.Compression.ZipFile.OpenRead(Directory.EnumerateFiles(Path.Combine(PrivateServer.Root(), "third_party", "download"), "Firebird-5.0*.zip").Order().Last()))
            System.IO.Compression.ZipFileExtensions.ExtractToFile(kit.GetEntry("examples/prebuilt/plugins/fbSampleDbCrypt.dll")!, server.PathOf(@"plugins\fbSampleDbCrypt.dll"));
        await File.WriteAllTextAsync(server.PathOf(@"plugins\fbSampleDbCrypt.conf"), "Auto = true\n", TestFolder.Cancel);
        await _folder.Sql("4.0", server.PathOf("sales.fdb"), "create table t (id integer not null primary key, v varchar(20)); insert into t values (1, 'a secret');", create: "");
        await RunOn(server, "sales.fdb", "alter database encrypt with \"fbSampleDbCrypt\";");

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Single(result.Problems, problem => problem.Title == "This database is encrypted, and the new one is not");
        Assert.True((await File.ReadAllBytesAsync(result.Output!.Path, TestFolder.Cancel)).AsSpan().IndexOf("a secret"u8) > 0);
    }

    /// <summary>Nothing can be corrected in the database of a server, so every step has to live with such text.</summary>
    [Theory]
    [InlineData("Firebird-2.0.7"), InlineData("Firebird-2.1.7"), InlineData("Firebird-2.5.9")]
    public async Task Code_with_accents_from_another_character_set_is_no_obstacle_on_a_server(string kit)
    {
        using var server = new PrivateServer(kit);
        var file = server.PathOf("sales.fdb");
        // By the server itself: the file has to be of its version.
        await File.WriteAllTextAsync(_folder.File("create.sql"), $"""
            create database '{server.Host}:{file}' user 'SYSDBA' password '{PrivateServer.Password}';
            create table t (id integer not null primary key, v varchar(20), c computed by (v || 'CALCNAXY'), constraint ck check (v <> 'RULENAXY'));
            create unique index ux on t computed by (v || 'INDXNAXY');
            create view w as select id from t where v <> 'VIEWNAXY';
            insert into t (id, v) values (1, 'a'); insert into t (id, v) values (2, 'b'); commit;
            """, TestFolder.Cancel);
        server.RunHere("bin/isql.exe", "-q", "-bail", "-i", _folder.File("create.sql"));
        server.Stop();
        await Task.Delay(500, TestFolder.Cancel);
        foreach (var word in new[] { "CALC", "RULE", "INDX", "VIEW" }) ProblemTests.Patch(file, System.Text.Encoding.ASCII.GetBytes(word + "NAXY"), word + "\u00D1AXY");
        server.StartAgain();

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { NameCharset = "WIN1252", Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains("INDXÑAXY", await _folder.Value("5.0", result.Output!.Path, "select cast(rdb$expression_source as varchar(100) character set utf8) from rdb$indices where rdb$index_name = 'UX'"));
    }

    /// <summary>As a backup program leaves it that was interrupted: all changes since then are in a second file.</summary>
    [Theory]
    [InlineData("Firebird-2.5.9", "2.5"), InlineData("Firebird-4.0", "4.0")]
    public async Task A_database_locked_for_nbackup_is_read_through_its_server(string kit, string engine)
    {
        using var server = new PrivateServer(kit);
        await _folder.Sql(engine, server.PathOf("sales.fdb"), "create table t (id integer not null primary key, v varchar(20)); insert into t values (1, 'before');", create: "");
        await RunOn(server, "sales.fdb", "alter database begin backup; commit; insert into t values (2, 'after'); update t set v = 'changed' where id = 1;");
        Assert.Contains("SERVER:DATABASE", Assert.Throws<UserException>(() => HeaderPage.Read(server.PathOf("sales.fdb"))).Advice);

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(["changed", "after"], await _folder.Values("5.0", result.Output!.Path, ["select v from t where id = 1", "select v from t where id = 2"]));
        Assert.True(File.Exists(server.PathOf("sales.fdb.delta"))); // still locked, as its owner left it
    }

    /// <summary>Raising a generator is never undone, not even by a transaction that may only read.</summary>
    [Theory]
    [InlineData("Firebird-2.0.7"), InlineData("Firebird-2.1.7"), InlineData("Firebird-2.5.9"), InlineData("Firebird-3.0"), InlineData("Firebird-4.0")]
    public async Task Nothing_raises_a_generator_of_the_server(string kit)
    {
        using var server = new PrivateServer(kit);
        var version = kit[9..12];
        var isBefore25 = version is "2.0" or "2.1";
        var engine = isBefore25 ? "2.5" : version;
        // Each way in a table of its own, because one such column is enough for a table.
        List<(string Name, string Sql)> ways = isBefore25 ? [] : [("procedure", "(select x from next_one)"), ("view", "(select sum(x) from behind)")];
        if (version[0] >= '3') ways.InsertRange(0, [("function", "next_three()"), ("hidden", "hidden()")]);
        var sql = $$"""
            create generator g; set generator g to 5; create generator h; commit;
            set term ^;
            create procedure next_one returns (x integer) as begin x = gen_id(h, 1); suspend; end^
            {{(version[0] >= '3' ? "create function next_two returns integer as begin return gen_id(h, 1); end^ create function next_three returns integer as begin return next_two(); end^ create function plain returns integer as begin return 3; end^ create function hidden returns integer as declare x integer; begin execute statement 'select gen_id(h, 1) from rdb$database' into x; return x; end^" : "")}}
            set term ;^
            {{(version[0] >= '3' ? "commit; update rdb$functions set rdb$function_source = null where rdb$function_name = 'HIDDEN';" : "")}}
            create domain low as integer check (value < 100 + gen_id(h, 1));
            create domain high as integer check (value < 100 + (select x from next_one));
            create table counted (id integer not null primary key, a low, c high, b integer check (b < 100 + gen_id(h, 1)), twice computed by (id * 2), n computed by (gen_id(g, 1)){{(isBefore25 ? "" : ", m computed by ((select x from next_one))")}}{{(version[0] >= '3' ? ", o computed by (next_three())" : "")}}, p computed by (n + 1));
            create table other (id integer not null primary key, q computed by ((select sum(p) from counted)));
            {{(isBefore25 ? "" : "create view behind (x) as select x from next_one;")}}
            {{string.Concat(ways.Select(way => $"create table through_{way.Name} (id integer not null primary key, q computed by ({way.Sql})); commit; insert into through_{way.Name} (id) values (1);\n"))}}
            create table harmless (id integer not null primary key, twice computed by (id * {{(version[0] >= '3' ? "plain()" : "3")}}));
            commit;
            insert into counted (id, a, b, c) values (1, 1, 1, 1); insert into counted (id, a, b, c) values (2, 2, 2, 2); insert into other (id) values (1); insert into harmless (id) values (4);
            commit;
            set generator h to 0;
            """;
        if (isBefore25)
        {
            File.Copy(_folder.Fixture($"fb{version[0]}{version[2]}-clean"), server.PathOf("sales.fdb"));
            await RunOn(server, "sales.fdb", sql);
        }
        else
        {
            await _folder.Sql(engine, _folder.File("source.fdb"), sql, create: "");
            File.Copy(_folder.File("source.fdb"), server.PathOf("sales.fdb"));
        }

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(["Computed columns of COUNTED", "Computed columns of OTHER", .. ways.Select(way => $"Computed columns of THROUGH_{way.Name.ToUpperInvariant()}")], result.Differences.Where(difference => difference.What.StartsWith("Computed")).Select(difference => difference.What));
        const string counters = "select gen_id(g, 0) || '/' || gen_id(h, 0) from rdb$database";
        Assert.Equal("5/0", await _folder.Value("5.0", _folder.File("sales.fb50.fdb"), counters));
        File.Copy(server.PathOf("sales.fdb"), _folder.File("after.fdb"));
        Assert.Equal("5/0", await _folder.Value(engine, _folder.File("after.fdb"), counters));
    }

    /// <summary>gbak would write the shadow again where the original has it, and give the database to the login.</summary>
    [Fact]
    public async Task The_shadow_is_left_alone_and_a_new_owner_is_said()
    {
        using var old = new PrivateServer("Firebird-2.5.9");
        using var server = new PrivateServer("Firebird-5.0");
        await _folder.Sql("2.5", _folder.File("source.fdb"), "create table t (id integer); commit; insert into t values (1);", user: "MARIA", create: "");
        File.Copy(_folder.File("source.fdb"), old.PathOf("sales.fdb"));
        await RunOn(old, "sales.fdb", $"create shadow 1 '{old.PathOf("sales.shd")}';");
        var options = From(old, "sales.fdb");

        var local = await _folder.Upgrade(options with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });
        Assert.True(local.Verified, UpgradeTests.Describe(local));
        Assert.Contains(local.Differences, difference => difference.What == "Shadow");
        Assert.DoesNotContain(local.Differences, difference => difference.What == "Owner");

        var remote = await _folder.Upgrade(options with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password });
        Assert.True(remote.Verified, UpgradeTests.Describe(remote));
        Assert.Contains(remote.Differences, difference => difference.What == "Owner" && difference.Detail.Contains("was MARIA, is SYSDBA"));

        // The old server still keeps its shadow.
        await RunOn(old, "sales.fdb", "insert into t values (2);");
        Assert.True(File.Exists(old.PathOf("sales.shd")));
    }

    [Fact]
    public async Task A_database_in_several_files_is_read_through_its_server()
    {
        using var server = new PrivateServer("Firebird-2.0.7");
        await File.WriteAllTextAsync(_folder.File("create.sql"), $"""
            create database '{server.Host}:{server.PathOf("sales.fdb")}' page_size 4096 length 200 pages file '{server.PathOf("sales.002")}';
            create table t (id integer not null primary key, x varchar(4000));
            commit;
            {string.Join("\n", Enumerable.Range(1, 200).Select(id => $"insert into t values ({id}, '{string.Concat(Enumerable.Range(id, 900))}');"))}
            commit;
            """, TestFolder.Cancel);
        var made = await Tool.Run(new Engine("2.5"), "isql", ["-q", "-bail", "-i", "create.sql"], _folder.Path, "SYSDBA", PrivateServer.Password, null, TestFolder.Cancel);
        Assert.True(made.ExitCode == 0, string.Join("\n", made.Output));

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(200, result.Rows);
        Assert.True(new FileInfo(server.PathOf("sales.002")).Length > 100_000, "The rows were meant to reach the second file.");
    }

    [Fact]
    public async Task Someone_who_does_not_own_the_database_can_check_it()
    {
        using var server = new PrivateServer("Firebird-5.0", "create user reader password 'reader' using plugin Srp;\ncommit;\n");
        File.Copy(await NewDatabase(), server.PathOf("sales.fdb"));
        var there = new Location(server.Host, server.PathOf("sales.fdb"));

        Assert.Empty(await Verifier.Run(there, there, new UpgradeOptions(there, Engine.V50) { User = "READER", Password = "reader" }, _folder, TestFolder.Cancel));
    }

    /// <summary>The owner is enough. Anybody else is told whom to ask, and not that the database is damaged.</summary>
    [Theory]
    [InlineData("Firebird-2.5.9"), InlineData("Firebird-3.0")]
    public async Task The_owner_can_upgrade_and_a_stranger_is_told_who_can(string kit)
    {
        var isOld = kit == "Firebird-2.5.9";
        var plugin = isOld ? "" : " using plugin Srp";
        var users = $"create user JOE password 'joe'{plugin};\ncreate user ANN password 'ann'{plugin};\ncommit;\n";
        using var server = new PrivateServer(kit, isOld ? "" : users + "grant create database to user JOE;\ncommit;\n");
        // The 2.5 server has no other way in than through a database.
        if (isOld) await Isql($"create database '{server.Host}:{server.PathOf("any.fdb")}' user 'SYSDBA' password '{PrivateServer.Password}';\n{users}");
        var there = $"{server.Host}:{server.PathOf("sales.fdb")}";
        await Isql($"create database '{there}' user 'JOE' password 'joe' page_size 8192;\ncreate table t (id integer); create table secret (id integer); create generator g; insert into secret values (1); grant select on t to public;\ncommit;\n");
        UpgradeOptions As(string user) => From(server, "sales.fdb") with { User = user, Password = user.ToLowerInvariant(), Output = new Location(null, _folder.File("sales.fb50.fdb")) };

        if (isOld)
        {
            var result = await _folder.Upgrade(As("ANN"));
            var problem = Assert.Single(result.Problems);
            Assert.Equal(("1 table cannot be read with this login", ProblemKind.Blocks, "SECRET"), (problem.Title, problem.Kind, Assert.Single(problem.Items).Split(':')[0]));
            Assert.Contains("the login that owns the database, or SYSDBA", problem.Advice);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(As("ANN")));
            Assert.StartsWith("This login has too few rights: no permission for", error.Message);
            Assert.Contains("the login that owns the database, or SYSDBA", error.Advice);
        }
        Assert.False(File.Exists(_folder.File("sales.fb50.fdb")));
        var own = await _folder.Upgrade(As("JOE"));
        Assert.True(own.Verified, UpgradeTests.Describe(own));

        async Task Isql(string sql)
        {
            await File.WriteAllTextAsync(_folder.File("script.sql"), sql, TestFolder.Cancel);
            server.RunHere(isOld ? "bin/isql.exe" : "isql.exe", "-q", "-bail", "-i", _folder.File("script.sql"));
        }
    }

    private async Task<string> NewDatabase()
    {
        var file = _folder.File("source.fdb");
        await _folder.Sql("5.0", file, "create table t (id integer not null primary key); insert into t values (1); commit; grant select on t to public;", create: "");
        return file;
    }

    [Theory]
    [InlineData("Firebird-2.0.7"), InlineData("Firebird-2.1.7"), InlineData("Firebird-2.5.9")]
    public async Task What_can_only_be_repaired_in_a_file_says_so(string kit)
    {
        using var server = new PrivateServer(kit);
        File.Copy(_folder.Fixture("fb20-accents"), server.PathOf("sales.fdb"));

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { NameCharset = "WIN1252", Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.Null(result.Output);
        Assert.Contains(result.Problems, problem => problem.Kind == ProblemKind.Blocks && problem.Advice.Contains("Copy the database file from the server"));
        Assert.DoesNotContain(result.Problems, problem => problem.Advice.Contains("damaged"));
        if (kit != "Firebird-2.5.9") return;
        Assert.Contains(result.Problems, problem => problem.Items.Contains("País: Malformed string"));

        await _folder.Sql("2.5", server.PathOf("ascii.fdb"), "create table t (v varchar(9) character set ascii); insert into t values (_none x'F1');", create: "");
        result = await _folder.Upgrade(From(server, "ascii.fdb") with { Output = new Location(null, _folder.File("ascii.fb50.fdb")) });
        Assert.Contains(result.Problems, problem => problem.Kind == ProblemKind.Blocks && problem.Items.Contains("T.V: 1 row") && problem.Advice.Contains("Copy the database file from the server"));

        async Task Mixed(string name, string v, string spoiled)
        {
            await _folder.Sql("2.5", server.PathOf(name), $"create table t (id integer not null primary key, v varchar(20) character set unicode_fss, w varchar(20) character set utf8); insert into t (id, {v}) values (1, 'ESPANAXY'); insert into t (id, v) values (2, 'ESPA\u00D1A');", create: "");
            ProblemTests.Patch(server.PathOf(name), "ESPANAXY"u8, spoiled);
        }
        async Task Refused(string name, string? charset, string title, string item)
        {
            var refusal = await _folder.Upgrade(From(server, name) with { DataCharset = charset, Output = new Location(null, _folder.File("mixed.fb50.fdb")) });
            Assert.Null(refusal.Output);
            Assert.True(refusal.Problems.Any(problem => problem.Kind == ProblemKind.Blocks && problem.Title.Contains(title) && string.Join('|', problem.Items).Contains(item)
                && problem.Advice.Contains("Copy the database file from the server")), UpgradeTests.Describe(refusal));
        }
        await Mixed("mixed.fdb", "v", "ESPA\u00D1AXY");
        await Refused("mixed.fdb", "WIN1252", "T.V mixes text in WIN1252 with text that is already right", "1 row is wrong|1 row is right");
        await Refused("mixed.fdb", "T.V=WIN1252", "On a server only one character set can be given", "");
        await Mixed("utf8.fdb", "w", "ESPA\u00D1AXY");
        await Refused("utf8.fdb", null, "Some UTF8 columns hold text that is not UTF-8", "T.W");

        await _folder.Sql("2.5", server.PathOf("long.fdb"), "create table t (id integer not null primary key, v varchar(9) character set unicode_fss); insert into t values (1, _unicode_fss 'ten letters');", create: "");
        result = await _folder.Upgrade(From(server, "long.fdb") with { Output = new Location(null, _folder.File("long.fb50.fdb")) });
        Assert.Contains(result.Problems, problem => problem.Kind == ProblemKind.Blocks && problem.Items.Contains("T.V: ID = 1") && problem.Advice.Contains("Copy the database file from the server") && problem.Advice.Contains("T.V 11."));
    }

    [Fact]
    public async Task Emoji_in_an_old_Unicode_column_reach_a_server_but_cannot_be_read_from_one()
    {
        var source = _folder.File("emoji.fdb");
        await _folder.Sql("2.5", source, "create table t (id integer not null primary key, a varchar(10) character set unicode_fss); commit; insert into t values (1, '😀');", create: "");
        using (var server = new PrivateServer("Firebird-5.0"))
        {
            var there = new Location(server.Host, server.PathOf("emoji.fdb"));
            var result = await _folder.Upgrade(_folder.Options(source) with { Output = there, TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password });
            Assert.True(result.Verified, UpgradeTests.Describe(result));
        }
        using (var server = new PrivateServer("Firebird-2.5.9"))
        {
            File.Copy(source, server.PathOf("emoji.fdb"));
            var result = await _folder.Upgrade(From(server, "emoji.fdb") with { Output = new Location(null, _folder.File("out.fdb")) });
            Assert.Null(result.Output);
            Assert.Contains(result.Problems, problem => problem.Kind == ProblemKind.Blocks && problem.Items.Contains("T.A: 1 row") && problem.Advice.Contains("Copy the database file from the server"));
        }
    }

    [Fact]
    public async Task A_local_file_becomes_a_database_on_a_new_server()
    {
        using var server = new PrivateServer("Firebird-5.0");
        var output = new Location(server.Host, server.PathOf("sales.fdb"));
        var options = _folder.Options(_folder.Fixture("fb20-udf")) with { Output = output, TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password };

        var result = await _folder.Upgrade(options);

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Repairs, repair => repair.Contains("index"));
        // The same name again: what is there now must survive.
        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(options));
        Assert.Contains("already exists", error.Message);
        Assert.True(File.Exists(output.Path));
        Assert.Empty(await Verifier.Run(output, output, options with { User = "SYSDBA", Password = PrivateServer.Password }, _folder, TestFolder.Cancel));
    }

    [Fact]
    public async Task A_path_on_a_server_with_letters_of_another_language_needs_an_alias()
    {
        var path = new[] { @"C:\Данные\x.fdb", @"C:\données ÿ\x.fdb" }.First(path => AnsiPath.TryEncode(path) is null);
        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Check(_folder.Options("localhost/1:" + path) with { User = "SYSDBA", Password = "x" }));
        Assert.Contains("alias", error.Advice);
    }

    /// <summary>An older database, one of a newer server, or no database at all: the server cannot say that it is there.</summary>
    [Theory]
    [InlineData("Firebird-5.0", "5.0"), InlineData("Firebird-4.0", "4.0"), InlineData("Firebird-3.0", "3.0")]
    public async Task What_the_server_cannot_open_is_not_replaced_either(string kit, string target)
    {
        using var server = new PrivateServer(kit);
        await File.WriteAllTextAsync(server.PathOf("notes.fdb"), new string('x', 20_000), TestFolder.Cancel);
        await File.WriteAllTextAsync(server.PathOf("empty.fdb"), "", TestFolder.Cancel);
        var source = _folder.Fixture("fb20-clean");
        File.Copy(source, server.PathOf("old.fdb"));

        foreach (var name in (string[])["notes.fdb", "empty.fdb", "old.fdb"])
        {
            var before = await File.ReadAllBytesAsync(server.PathOf(name), TestFolder.Cancel);
            var options = _folder.Options(source, target) with { Output = new Location(server.Host, server.PathOf(name)), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password };

            var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(options, isForeseen: false));

            Assert.StartsWith("The server cannot create", error.Message);
            Assert.Contains("never replaces a file", error.Advice);
            Assert.DoesNotContain("Read", _folder.Steps);
            Assert.Equal(before, await File.ReadAllBytesAsync(server.PathOf(name), TestFolder.Cancel));
        }
    }

    [Theory]
    [InlineData("JOE", "joe", "sales.fdb", "This login has too few rights", "or SYSDBA")]
    [InlineData("SYSDBA", PrivateServer.Password, @"no such folder\sales.fdb", "The server cannot create", "The folder has to exist on the server")]
    public async Task A_database_that_the_server_cannot_create_stops_the_run_before_the_work(string user, string password, string name, string message, string advice)
    {
        using var server = new PrivateServer("Firebird-5.0", "create user JOE password 'joe' using plugin Srp;\ncommit;\n");
        var options = _folder.Options(_folder.Fixture("fb20-clean")) with { Output = new Location(server.Host, server.PathOf(name)), TargetUser = user, TargetPassword = password };

        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(options, isForeseen: false));

        Assert.StartsWith(message, error.Message);
        Assert.Contains(advice, error.Advice);
        Assert.DoesNotContain("Read", _folder.Steps);
        Assert.False(File.Exists(server.PathOf("sales.fdb")));
    }

    [Theory]
    [InlineData("Repair"), InlineData("Verify")]
    public async Task Cancelling_removes_the_unfinished_database_from_the_server(string step)
    {
        using var server = new PrivateServer("Firebird-5.0");
        using var cancel = new CancellationTokenSource();
        var options = _folder.Options(_folder.Fixture("fb21-employee")) with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Upgrader(options, new UpgradeTests.CancelAt(step, cancel)).Upgrade(cancel.Token));

        Assert.False(File.Exists(server.PathOf("sales.fdb")));
    }

    [Theory]
    [InlineData("Firebird-2.5.9", "Read"), InlineData("Firebird-2.5.9", "Check"), InlineData("Firebird-2.5.9", "Convert"), InlineData("Firebird-3.0", "Read"), InlineData("Firebird-3.0", "Convert")]
    [InlineData("Firebird-5.0", "Convert"), InlineData("Firebird-5.0", "Repair"), InlineData("Firebird-5.0", "Verify")]
    public async Task A_server_that_stops_ends_the_run_with_a_reason(string kit, string step)
    {
        using var server = new PrivateServer(kit);
        var isTarget = kit == "Firebird-5.0";
        var output = _folder.File("sales.fb50.fdb");
        if (!isTarget) await _folder.Sql(kit[9..12], server.PathOf("sales.fdb"), "create table t (id integer); insert into t values (1);", create: "");
        var options = isTarget
            ? _folder.Options(_folder.Fixture("fb21-employee")) with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password }
            : From(server, "sales.fdb") with { Output = new Location(null, output) };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => new Upgrader(options, new StopAt(step, server)).Upgrade(TestFolder.Cancel));

        TestContext.Current.TestOutputHelper?.WriteLine($"{kit} {step}: {error.GetType().Name} {error.Message} | {UserException.AdviceFor(error)}");
        Assert.True(error is UserException or FirebirdException);
        Assert.Matches("connect", error.Message + UserException.AdviceFor(error)); // what happened
        Assert.False(string.IsNullOrEmpty(UserException.AdviceFor(error)));
        Assert.Equal(step is "Repair" or "Verify", UserException.AdviceFor(error)!.Contains("An incomplete database is left"));
        Assert.False(File.Exists(output));
    }

    private sealed class StopAt(string step, PrivateServer server) : IProgressView
    {
        public void Begin(string name) { if (name == step) server.Stop(); }
        public void Detail(string text, double done) { }
        public void End(string summary) { }
    }

    [Fact]
    public async Task A_password_may_have_letters_outside_Western_Europe()
    {
        Assert.SkipUnless(AnsiPath.TryEncode("€ñ") is not null, "This Windows has no such letters in its code page.");
        using var server = new PrivateServer("Firebird-5.0", "create user JOSE password 'secr€t-ñ' using plugin Srp grant admin role;\ncommit;\n");
        var options = _folder.Options(_folder.Fixture("fb20-udf")) with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "JOSE", TargetPassword = "secr€t-ñ" };

        var result = await _folder.Upgrade(options);

        Assert.True(result.Verified, UpgradeTests.Describe(result));
    }

    [Fact]
    public async Task A_wrong_password_and_a_wrong_version_are_explained()
    {
        using var server = new PrivateServer("Firebird-5.0");
        var options = _folder.Options(_folder.Fixture("fb20-clean"), "4.0") with { Output = new Location(server.Host, server.PathOf("sales.fdb")), TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password };

        var version = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(options));
        Assert.Contains("not Firebird 4.0", version.Message);

        await Assert.ThrowsAsync<FirebirdException>(() => _folder.Upgrade(options with { Target = Engine.V50, TargetPassword = "wrong" }));
        Assert.False(File.Exists(server.PathOf("sales.fdb")));
    }

    [Fact]
    public async Task A_database_that_appears_during_the_run_survives()
    {
        using var server = new PrivateServer("Firebird-5.0");
        var output = new Location(server.Host, server.PathOf("sales.fdb"));
        var options = _folder.Options(_folder.Fixture("fb20-clean")) with { Output = output, TargetUser = "SYSDBA", TargetPassword = PrivateServer.Password };
        // Someone else creates the name after the check, so only gbak can refuse it.
        var upgrader = new Upgrader(options, _folder) { Confirm = _ => { File.Copy(_folder.Fixture("fb21-clean"), output.Path); return true; } };

        await Assert.ThrowsAsync<UserException>(() => upgrader.Upgrade(TestFolder.Cancel));

        Assert.Equal(TestFolder.Hash(_folder.File("fb21-clean.fdb")), TestFolder.Hash(output.Path));
    }
}
