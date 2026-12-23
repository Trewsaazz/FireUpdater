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

    [Fact]
    public async Task Old_accounts_get_new_passwords_on_the_new_server()
    {
        var script = UserScript.Write(await UserScript.Read(await OldAccounts(), _folder, TestFolder.Cancel), keepPasswords: false);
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
        var script = UserScript.Write(await UserScript.Read(await OldAccounts(), _folder, TestFolder.Cancel), keepPasswords: true);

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
        var users = await UserScript.Read(copy, _folder, TestFolder.Cancel);
        Assert.True(users.Single(user => user.Name == "José").Admin);

        using var server = new PrivateServer("Firebird-5.0", users: UserScript.Write(users, keepPasswords: true));

        Assert.Contains("5.0", await SignIn(server, "\"José\"", "Contraseña"));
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
