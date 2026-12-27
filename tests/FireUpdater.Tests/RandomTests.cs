using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FireUpdater.Tests;

/// <summary>
/// Databases that nobody thought of. A few with every run, always the same. With FIREUPDATER_RANDOM=200 that many new
/// ones, which is what the nightly job does. The message of a failure names the seed, and FIREUPDATER_SEED repeats it.
/// </summary>
public sealed class RandomTests
{
    [Theory]
    [InlineData("2.0"), InlineData("2.1"), InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task Random_databases_arrive_identical(string engine)
    {
        Assert.SkipWhen(MadeBy?.StartsWith(engine, StringComparison.Ordinal) == false, "FIREUPDATER_MADE_BY asks for another version.");
        var count = int.Parse(Environment.GetEnvironmentVariable("FIREUPDATER_RANDOM") ?? "4", CultureInfo.InvariantCulture);
        var first = Environment.GetEnvironmentVariable("FIREUPDATER_SEED") is { } seed ? int.Parse(seed, CultureInfo.InvariantCulture) : count > 4 ? Random.Shared.Next(1 << 30) : 1;
        // 2.0 and 2.1 are not among the engines shipped here with their isql, so their own servers make these.
        using var server = engine switch { "2.0" => new PrivateServer("Firebird-2.0.7"), "2.1" => new PrivateServer("Firebird-2.1.7"), _ => null };
        var failures = new List<string>();
        await Parallel.ForEachAsync(Enumerable.Range(first, count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TestFolder.Cancel }, async (number, _) =>
        {
            try { await Try(number, engine, server); }
            catch (Exception error) when (error is not OperationCanceledException) { lock (failures) failures.Add($"FIREUPDATER_SEED={number} from {engine}: {error.Message}"); }
        });
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    /// <summary>Another release of a version, such as "3.0.0", whose isql and engine someone put in engines/3.0.0. Only this version is tested then.</summary>
    private static string? MadeBy => Environment.GetEnvironmentVariable("FIREUPDATER_MADE_BY");

    private enum Damage { Zeros, Nonsense, Cut, Bytes }

    /// <summary>
    /// Firebird has no checksums, so it may pass over a damaged page without a word. A run may stop and say why. When it
    /// says "identical", all of the healthy database has to be there. The first page is left out: without it nothing says
    /// that the file is a database.
    /// </summary>
    [Theory]
    [InlineData("2.1", false), InlineData("3.0", false), InlineData("4.0", false), InlineData("2.1", true), InlineData("3.0", true), InlineData("4.0", true)]
    public async Task A_damaged_page_never_loses_rows_without_a_word(string engine, bool isBackup)
    {
        var count = int.Parse(Environment.GetEnvironmentVariable("FIREUPDATER_RANDOM") ?? "6", CultureInfo.InvariantCulture);
        var first = Environment.GetEnvironmentVariable("FIREUPDATER_SEED") is { } seed ? int.Parse(seed, CultureInfo.InvariantCulture) : count > 6 ? Random.Shared.Next(1 << 30) : 1;
        using var made = new TestFolder();
        var healthy = engine == "2.1" ? made.Fixture("fb21-employee", "healthy.fdb") : made.File("healthy.fdb");
        if (engine != "2.1") await made.Sql(engine, healthy, engine == "3.0" ? SampleDatabases.From30 : SampleDatabases.From40, create: "");
        static Task<Fingerprint> Read(UpgradeResult result, TestFolder folder) =>
            WorkerProcess.Run<Fingerprint>(new WorkerRequest(WorkerTask.Fingerprint, "5.0", result.Output!.Path), folder.Path, null, TestFolder.Cancel);
        if (isBackup)
        {
            var backup = await Tool.Run(new Engine(engine == "2.1" ? "2.5" : engine), "gbak", ["-b", healthy, "healthy.fbk"], made.Path, null, null, null, TestFolder.Cancel);
            Assert.True(backup.ExitCode == 0, string.Join("\n", backup.Output));
            healthy = made.File("healthy.fbk");
        }
        var expected = await Read(await made.Upgrade(made.Options(healthy)), made);
        var bytes = await File.ReadAllBytesAsync(healthy, TestFolder.Cancel);
        var size = isBackup ? 1024 : BitConverter.ToUInt16(bytes, 16);

        var (failures, outcomes) = (new List<string>(), new List<string>());
        await Parallel.ForEachAsync(Enumerable.Range(first, count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TestFolder.Cancel }, async (number, _) =>
        {
            var random = new Random(number);
            var page = 1 + random.Next(bytes.Length / size - 1);
            using var folder = new TestFolder();
            var damaged = bytes.ToArray();
            var kind = (Damage)random.Next(4);
            if (kind is Damage.Zeros or Damage.Nonsense) damaged.AsSpan(page * size, size).Fill(kind == Damage.Zeros ? (byte)0 : (byte)0xEE);
            if (kind == Damage.Cut) damaged = damaged[..(page * size + random.Next(size))];
            if (kind == Damage.Bytes) for (var i = random.Next(1, 20); i > 0; i--) damaged[page * size + random.Next(size)] = (byte)random.Next(256);
            var source = folder.File("source.fdb");
            await File.WriteAllBytesAsync(source, damaged, TestFolder.Cancel);
            var name = $"FIREUPDATER_SEED={number} from {engine}{(isBackup ? " backup" : "")}, page {page} of type {bytes[page * size]}: {kind}";
            string outcome;
            try
            {
                var result = await folder.Upgrade(folder.Options(source));
                outcome = result.Verified ? "identical" : $"stopped: {UpgradeTests.Describe(result)}";
                if (!result.Verified && !result.IsBlocked && kind != Damage.Bytes) lock (failures) failures.Add($"{name}: {outcome}");
                // Other bytes in a value are just another value: then the result has to be like the damaged file, not the healthy one.
                var lost = !result.Verified || kind == Damage.Bytes || isBackup && kind != Damage.Cut ? [] : Comparer.Compare(expected, await Read(result, folder), []).Where(difference => difference.Severity != Severity.Note).ToList();
                if (lost.Count > 0) lock (failures) failures.Add($"{name}: says identical, but: {string.Join("; ", lost.Select(difference => $"{difference.What} {difference.Detail}"))}");
            }
            catch (UserException error) when (error.Advice?.Contains(isBackup ? Session.DamagedBackup : FirebirdException.DamageAdvice, StringComparison.Ordinal) == true) { outcome = $"stopped: {error.Message} {error.Advice}"; }
            // What the engine says about scrambled system tables has no end.
            catch (Exception error) when (kind == Damage.Bytes && error is FirebirdException or UserException { Advice: not null } && (error as UserException)?.Advice?.Contains("mistake in FireUpdater", StringComparison.Ordinal) != true) { outcome = $"stopped: {error.Message}"; }
            catch (Exception error) when (error is not OperationCanceledException) { outcome = "failed"; lock (failures) failures.Add($"{name}: {error.Message}"); }
            lock (outcomes) outcomes.Add($"{name}: {outcome.ReplaceLineEndings(" ")}");
        });
        if (Environment.GetEnvironmentVariable("FIREUPDATER_OUTCOMES") is { } log) await File.WriteAllLinesAsync($"{log}-{engine}{(isBackup ? "b" : "")}.txt", outcomes.Order(), TestFolder.Cancel);
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    private static async Task Try(int seed, string engine, PrivateServer? server)
    {
        using var folder = new TestFolder();
        var database = new RandomDatabase(seed, engine);
        var source = folder.File("source.fdb");
        if (server is null) await folder.Sql(MadeBy ?? engine, source, database.Sql, create: database.Create);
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
        // An opinion that is not ours: what isql prints on both sides.
        var reader = Engine.ForSource(engine);
        Assert.Equal(await Dump(folder, reader.Version, source, database), await Dump(folder, target.Version, result.Output!.Path, database));
        // And another: a database that needs no help comes out as the one that Firebird makes alone, byte for byte.
        if (result.Repairs.Count > 0) return;
        await Gbak(folder, reader, "-b", "-g", "source.fdb", "plain.fbk");
        var hasSmallPages = BitConverter.ToUInt16(await File.ReadAllBytesAsync(source, TestFolder.Cancel), 16) < 8192;
        await Gbak(folder, target, ["-c", .. hasSmallPages ? new[] { "-p", "8192" } : [], "plain.fbk", "plain.fdb"]);
        File.Copy(result.Output!.Path, folder.File("fires.fdb"));
        byte[] plain = [], fires = [];
        for (var round = 1; round <= 3; round++)
        {
            // A backup has the place of each blob in the file, and once in some hundred times a restore puts one elsewhere.
            // Another restore gives them new places, and nothing else.
            foreach (var name in round == 1 ? [] : new[] { "plain", "fires" })
            {
                File.Delete(folder.File($"{name}.fdb"));
                await Gbak(folder, target, "-c", $"{name}2.fbk", $"{name}.fdb");
            }
            await Gbak(folder, target, "-b", "-g", "fires.fdb", "fires2.fbk");
            await Gbak(folder, target, "-b", "-g", "plain.fdb", "plain2.fbk");
            (plain, fires) = (await Backup(folder.File("plain2.fbk"), "plain.fdb"), await Backup(folder.File("fires2.fbk"), "fires.fdb"));
            if (plain.AsSpan().SequenceEqual(fires)) return;
        }
        var at = plain.AsSpan().CommonPrefixLength(fires);
        string Around(byte[] bytes) => string.Concat(Encoding.Latin1.GetString(bytes[Math.Max(0, at - 300)..Math.Min(bytes.Length, at + 100)]).Select(letter => letter is >= ' ' and <= '~' ? letter : '.'));
        Assert.Fail($"to {target}: the backups of {plain.Length} and {fires.Length} bytes differ from byte {at}:\n{Around(plain)}\n{Around(fires)}");
    }

    private static async Task Gbak(TestFolder folder, Engine engine, params string[] arguments)
    {
        var result = await Tool.Run(engine, "gbak", arguments, folder.Path, "SYSDBA", null, null, TestFolder.Cancel);
        Assert.True(result.ExitCode == 0, $"gbak of {engine}: {string.Join("\n", result.Output)}");
    }

    /// <summary>A backup file without the name of the database and the time, which are in its first part.</summary>
    private static async Task<byte[]> Backup(string file, string name)
    {
        var bytes = await File.ReadAllBytesAsync(file, TestFolder.Cancel);
        var start = Encoding.Latin1.GetString(bytes, 0, 1024);
        // The first name is followed by a type and a length, and then the time as "Sun Dec 27 03:13:37 2026".
        var time = start.IndexOf(name, StringComparison.OrdinalIgnoreCase) + name.Length + 2;
        Assert.True(start[time - 1] == 24, "This is not how a backup starts.");
        start = start.Remove(time, 24).Replace(name, "", StringComparison.OrdinalIgnoreCase);
        return [.. Encoding.Latin1.GetBytes(start), .. bytes[1024..]];
    }

    private static async Task<string> Dump(TestFolder folder, string engine, string file, RandomDatabase database)
    {
        await File.WriteAllTextAsync(folder.File("dump.sql"), $"connect '{file}' user 'SYSDBA';\n{database.Dump}", TestFolder.Cancel);
        var result = await Tool.Run(new Engine(engine), "isql", ["-q", "-bail", "-ch", "UTF8", "-i", "dump.sql"], folder.Path, "SYSDBA", null, null, TestFolder.Cancel);
        Assert.True(result.ExitCode == 0, string.Join("\n", result.Output));
        return string.Join("\n", result.Output);
    }
}
