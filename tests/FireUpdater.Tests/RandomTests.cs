using System.Globalization;

namespace FireUpdater.Tests;

/// <summary>
/// Databases that nobody thought of. A few with every run, always the same. With FIREUPDATER_RANDOM=200 that many new
/// ones, which is what the nightly job does. The message of a failure names the seed, and FIREUPDATER_SEED repeats it.
/// </summary>
public sealed class RandomTests
{
    [Theory]
    [InlineData("2.0"), InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task Random_databases_arrive_identical(string engine)
    {
        var count = int.Parse(Environment.GetEnvironmentVariable("FIREUPDATER_RANDOM") ?? "4", CultureInfo.InvariantCulture);
        var first = Environment.GetEnvironmentVariable("FIREUPDATER_SEED") is { } seed ? int.Parse(seed, CultureInfo.InvariantCulture) : count > 4 ? Random.Shared.Next(1 << 30) : 1;
        // 2.0 is not among the engines shipped here with their isql, so its own server makes these.
        using var server = engine == "2.0" ? new PrivateServer("Firebird-2.0.7") : null;
        var failures = new List<string>();
        await Parallel.ForEachAsync(Enumerable.Range(first, count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TestFolder.Cancel }, async (number, _) =>
        {
            try { await Try(number, engine, server); }
            catch (Exception error) when (error is not OperationCanceledException) { lock (failures) failures.Add($"FIREUPDATER_SEED={number} from {engine}: {error.Message}"); }
        });
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    private static async Task Try(int seed, string engine, PrivateServer? server)
    {
        using var folder = new TestFolder();
        var database = new RandomDatabase(seed, engine);
        var source = folder.File("source.fdb");
        if (server is null) await folder.Sql(engine, source, database.Sql, create: database.Create);
        else
        {
            var made = server.PathOf($"random{seed}.fdb");
            await File.WriteAllTextAsync(folder.File("make.sql"), $"create database '{server.Host}:{made}' user 'SYSDBA' password '{PrivateServer.Password}' {database.Create};\n{database.Sql}commit;\n", TestFolder.Cancel);
            server.RunHere("bin/isql.exe", "-q", "-bail", "-ch", "UTF8", "-i", folder.File("make.sql"));
            File.Copy(made, source);
        }
        var targets = Engine.Targets.Where(target => string.CompareOrdinal(target.Version, engine) > 0).ToArray();
        var target = targets[seed % targets.Length];

        var result = await folder.Upgrade(folder.Options(source, target.Version));

        Assert.True(result.Verified, $"to {target}: {UpgradeTests.Describe(result)}");
        // Two opinions that are not ours: Firebird's own check of the file, and what isql prints on both sides.
        var check = await Tool.Run(target, "gfix", ["-validate", "-full", result.Output!.Path], folder.Path, "SYSDBA", null, null, TestFolder.Cancel);
        Assert.True(check.ExitCode == 0 && check.Output.Count == 0, string.Join("\n", check.Output));
        Assert.Equal(await Dump(folder, engine == "2.0" ? "2.5" : engine, source, database), await Dump(folder, target.Version, result.Output!.Path, database));
    }

    private static async Task<string> Dump(TestFolder folder, string engine, string file, RandomDatabase database)
    {
        await File.WriteAllTextAsync(folder.File("dump.sql"), $"connect '{file}' user 'SYSDBA';\n{database.Dump}", TestFolder.Cancel);
        var result = await Tool.Run(new Engine(engine), "isql", ["-q", "-bail", "-ch", "UTF8", "-i", "dump.sql"], folder.Path, "SYSDBA", null, null, TestFolder.Cancel);
        Assert.True(result.ExitCode == 0, string.Join("\n", result.Output));
        return string.Join("\n", result.Output);
    }
}
