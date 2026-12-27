namespace FireUpdater.Tests;

/// <summary>What stops a program from signing in at the new server.</summary>
public sealed class ConnectionTestTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private Task<ConnectionTest.Outcome> Try(PrivateServer server, string path, string user = "SYSDBA", string password = PrivateServer.Password) =>
        ConnectionTest.Run(new Location(server.Host, path), user, password, _folder, TestFolder.Cancel);

    [Fact]
    public async Task Each_obstacle_is_explained()
    {
        // As a new server is out of the box: no old login method, and every connection encrypted.
        using var server = new PrivateServer("Firebird-5.0", users: "create user MARIA password 'secret' using plugin Srp;\ncommit;\n", access: "DatabaseAccess = Restrict .\n");
        await _folder.Sql("5.0", _folder.File("new.fdb"), "create table t (id integer);", create: "");
        await _folder.Sql("2.5", _folder.File("old.fdb"), "create table t (id integer);", create: "");
        File.Copy(_folder.File("new.fdb"), server.PathOf("sales.fdb"));
        File.Copy(_folder.File("old.fdb"), server.PathOf("old.fdb"));
        await File.AppendAllTextAsync(server.PathOf("databases.conf"), $"\nsales = {server.PathOf("sales.fdb")}\nlost = {server.PathOf("lost.fdb")}\n", TestFolder.Cancel);

        var good = await Try(server, "sales", "MARIA", "secret");
        Assert.True(good.SignsIn);
        Assert.Contains("5.0", good.Version);
        Assert.False(good.OldPrograms);
        Assert.Contains("fbclient.dll", Assert.Single(good.Obstacles).Advice);

        async Task Refused(string path, string expected, string user = "SYSDBA", string password = PrivateServer.Password)
        {
            var outcome = await Try(server, path, user, password);
            Assert.False(outcome.SignsIn);
            Assert.Contains(expected, Assert.Single(outcome.Obstacles).Title);
        }
        await Refused("sales", "password is wrong", "MARIA", "wrong");
        await Refused("sales", "password is wrong", "NOBODY");
        await Refused("lost", "cannot open");
        await Refused(server.PathOf("old.fdb"), "another version");
        await Refused(_folder.File("new.fdb"), "certain folders");
    }

    [Fact]
    public async Task Old_programs_can_sign_in_where_the_server_allows_it()
    {
        using var server = new PrivateServer("Firebird-5.0", users: "create user OLDWAY password 'secret' using plugin Legacy_UserManager;\ncreate user NEWWAY password 'secret' using plugin Srp;\ncommit;\n");
        await _folder.Sql("5.0", _folder.File("new.fdb"), "create table t (id integer);", create: "");
        File.Copy(_folder.File("new.fdb"), server.PathOf("sales.fdb"));

        Assert.Empty((await Try(server, server.PathOf("sales.fdb"), "OLDWAY", "secret")).Obstacles);
        var other = await Try(server, server.PathOf("sales.fdb"), "NEWWAY", "secret");
        Assert.True(other.SignsIn);
        Assert.Contains("Legacy_UserManager", Assert.Single(other.Obstacles).Advice);
    }

    /// <summary>As it comes out of the zip: the kit has no SYSDBA, and the helper of these tests makes one.</summary>
    [Theory]
    [InlineData("Firebird-3.0", "security3.fdb"), InlineData("Firebird-5.0", "security5.fdb")]
    public async Task A_new_server_without_users_is_explained(string kit, string users)
    {
        using var server = new PrivateServer(kit);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(Directory.EnumerateFiles(Path.Combine(PrivateServer.Root(), "third_party", "download"), kit + "*.zip").Order().Last()))
            System.IO.Compression.ZipFileExtensions.ExtractToFile(zip.Entries.Single(entry => entry.Name.Equals(users, StringComparison.OrdinalIgnoreCase)), server.PathOf(users), overwrite: true);

        var obstacle = Assert.Single((await Try(server, "x")).Obstacles);

        Assert.Equal("Nobody can sign in at this server yet", obstacle.Title);
        // The advice, to the letter.
        var lines = obstacle.Advice.Split('\n')[1..];
        Assert.Equal("isql -user SYSDBA security.db", lines[0]);
        await File.WriteAllLinesAsync(server.PathOf("typed.sql"), lines[1..], TestFolder.Cancel);
        server.Stop();
        server.RunHere("isql.exe", "-bail", "-user", "SYSDBA", "-i", "typed.sql", "security.db");
        server.StartAgain();
        await _folder.Sql(kit[^3..], server.PathOf("new.fdb"), "create table t (id integer);", create: "");
        var outcome = await Try(server, server.PathOf("new.fdb"), password: "A PASSWORD OF YOUR OWN");
        Assert.True(outcome.SignsIn, string.Join('\n', outcome.Obstacles));
    }

    [Fact]
    public async Task A_server_that_is_not_there_is_said()
    {
        var outcome = await ConnectionTest.Run(new Location("localhost/1", "x"), "SYSDBA", "x", _folder, TestFolder.Cancel);
        Assert.Contains("port 1 of localhost", Assert.Single(outcome.Obstacles).Title);
    }
}
