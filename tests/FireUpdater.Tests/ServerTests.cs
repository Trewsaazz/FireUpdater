namespace FireUpdater.Tests;

/// <summary>Sources and results on real servers.</summary>
public sealed class ServerTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static UpgradeOptions From(PrivateServer server, string name, string target = "5.0") =>
        new(new Location(server.Host, server.PathOf(name)), Engine.ForTarget(target)) { User = "SYSDBA", Password = PrivateServer.Password };

    [Theory]
    [InlineData("Firebird-2.0.7"), InlineData("Firebird-2.5.9")]
    public async Task A_database_on_an_old_server_becomes_a_local_file(string kit)
    {
        using var server = new PrivateServer(kit);
        File.Copy(_folder.Fixture("fb20-clean"), server.PathOf("sales.fdb"));

        var result = await _folder.Upgrade(From(server, "sales.fdb") with { Output = new Location(null, _folder.File("sales.fb50.fdb")) });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(kit[9..12], result.SourceVersion);
        Assert.Equal("5.0", HeaderPage.Read(_folder.File("sales.fb50.fdb")).Version);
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
    }

    private async Task ChangeOn(PrivateServer server, string name)
    {
        await File.WriteAllTextAsync(_folder.File("change.sql"), "create table added_meanwhile (id integer);\ncommit;\n", TestFolder.Cancel);
        var result = await Tool.Run(new Engine("2.5"), "isql", ["-q", "-bail", "-i", "change.sql", $"{server.Host}:{server.PathOf(name)}"], _folder.Path, "SYSDBA", PrivateServer.Password, null, TestFolder.Cancel);
        Assert.True(result.ExitCode == 0, string.Join("\n", result.Output));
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
