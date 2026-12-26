namespace FireUpdater.Tests;

/// <summary>Every server version as the source and as the target of every other, and against files.</summary>
public sealed class ServerMatrixTests : IDisposable
{
    private static readonly string[] Sources = ["2.0", "2.5", "3.0", "4.0"], Targets = ["3.0", "4.0", "5.0"];
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Every_server_upgrades_to_every_newer_one_and_to_a_file()
    {
        var kits = Sources.Union(Targets).ToArray();
        var servers = new Dictionary<string, PrivateServer>();
        try
        {
            foreach (var version in kits) servers[version] = new PrivateServer($"Firebird-{version}.");
            await _folder.Sql("3.0", _folder.File("from30.fdb"), SampleDatabases.From30, create: "");
            await _folder.Sql("4.0", _folder.File("from40.fdb"), SampleDatabases.From40, create: "");
            _folder.Fixture("fb20-clean", "from20.fdb");
            _folder.Fixture("fb21-employee", "from25.fdb");
            foreach (var version in Sources) File.Copy(_folder.File($"from{version.Replace(".", "")}.fdb"), servers[version].PathOf("source.fdb"));

            // To a server, to a file, and from a file to a server.
            var pairs = Sources.SelectMany(from => Targets.Where(to => string.CompareOrdinal(to, from) > 0).Select(to => (From: from, To: to))).SelectMany(pair => new[] { (pair.From, pair.To, Way: "server to server"), (pair.From, pair.To, Way: "server to file"), (pair.From, pair.To, Way: "file to server") });
            var failures = new List<string>();
            await Parallel.ForEachAsync(pairs, new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = TestFolder.Cancel }, async (pair, _) =>
            {
                try
                {
                    using var own = new TestFolder();
                    var (from, to) = (servers[pair.From], servers[pair.To]);
                    var source = pair.Way == "file to server" ? new Location(null, _folder.File($"from{pair.From.Replace(".", "")}.fdb")) : new Location(from.Host, from.PathOf("source.fdb"));
                    var output = pair.Way == "server to file" ? new Location(null, own.File("result.fdb")) : new Location(to.Host, to.PathOf($"{pair.From} {pair.Way}.fdb"));
                    var result = await own.Upgrade(new UpgradeOptions(source, Engine.ForTarget(pair.To))
                    {
                        Output = output, WorkFolder = own.Path, User = source.IsServer ? "SYSDBA" : null, Password = source.IsServer ? PrivateServer.Password : null,
                        TargetUser = output.IsServer ? "SYSDBA" : null, TargetPassword = output.IsServer ? PrivateServer.Password : null,
                    });
                    Assert.True(result.Verified, UpgradeTests.Describe(result));
                    Assert.Equal(output, result.Output);
                }
                catch (Exception error) when (error is not OperationCanceledException) { lock (failures) failures.Add($"{pair.From} to {pair.To}, {pair.Way}: {error.Message} {(error as UserException)?.Advice}"); }
            });
            Assert.True(failures.Count == 0, string.Join("\n\n", failures));
        }
        finally { foreach (var server in servers.Values) server.Dispose(); }
    }
}
