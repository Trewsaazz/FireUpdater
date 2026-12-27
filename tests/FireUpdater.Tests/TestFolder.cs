using System.Security.Cryptography;

namespace FireUpdater.Tests;

/// <summary>A temporary folder with copies of fixtures, and shortcuts to run the program's parts on them.</summary>
internal sealed class TestFolder : IDisposable, IProgressView
{
    /// <summary>The program does this when it starts. A Firebird program that crashed would else wait for a click, and the tests with it.</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void WithoutErrorWindows() => Running.WithoutErrorWindows();

    public string Path { get; } = Directory.CreateTempSubdirectory("fireupdater-test-").FullName;

    public List<string> Steps { get; } = [];

    public static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public string Fixture(string name, string? copyAs = null)
    {
        var copy = File(copyAs ?? name + ".fdb");
        System.IO.File.Copy(System.IO.Path.Combine(AppContext.BaseDirectory, "fixtures", name + ".fdb"), copy);
        return copy;
    }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public static string Hash(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); // also while another program has it open
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public UpgradeOptions Options(string source, string target = "5.0") => new(Location.Parse(source), Engine.ForTarget(target));

    /// <param name="isForeseen">False for the few things that no check can know beforehand, and for a server that refuses the new database: a check does not ask where that goes.</param>
    public async Task<UpgradeResult> Upgrade(UpgradeOptions options, bool isForeseen = true)
    {
        if (!ChecksFirst || !isForeseen) return await Run(options, new Upgrader(options, this).Upgrade);
        var foretold = (await Check(options)).Problems.Where(problem => problem.Kind is ProblemKind.Blocks or ProblemKind.NeedsAnswer).Select(problem => problem.Title).ToList();
        Steps.Clear();
        UpgradeResult result;
        try { result = await Run(options, new Upgrader(options, this).Upgrade); }
        // A name that is taken is refused at once, and the check does not ask where the result goes.
        catch (Exception error) when (error is not OperationCanceledException && !error.Message.Contains("already exists", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The check did not foresee this: {error.Message}", error);
        }
        Assert.Equal(foretold, result.Problems.Where(problem => problem.Kind is ProblemKind.Blocks or ProblemKind.NeedsAnswer).Select(problem => problem.Title));
        Assert.True(result.Verified || foretold.Count > 0, $"The check saw nothing in the way. {UpgradeTests.Describe(result)}");
        return result;
    }

    /// <summary>Takes twice as long: every upgrade is checked first, and has to end as the check said.</summary>
    private static readonly bool ChecksFirst = Environment.GetEnvironmentVariable("FIREUPDATER_CHECK_FIRST") is not null;

    public Task<UpgradeResult> Check(UpgradeOptions options) => Run(options, new Upgrader(options, this).Check);

    /// <summary>What must hold for every run, however it ends: the source is as it was, nothing unfinished stays, and a result is sound.</summary>
    private async Task<UpgradeResult> Run(UpgradeOptions options, Func<CancellationToken, Task<UpgradeResult>> run)
    {
        var source = options.Source is { IsServer: false } file && System.IO.File.Exists(file.Path) ? file.Path : null;
        var before = source is null ? "" : Hash(source);
        try
        {
            var result = await run(Cancel);
            if (result is { Verified: true, Output: { IsServer: false } output })
            {
                // An opinion that is not ours: Firebird's own check of the file. Of a copy, under a name that gfix can take.
                System.IO.File.Copy(output.Path, File("checked.fdb"));
                var check = await Tool.Run(options.Target, "gfix", ["-validate", "-full", File("checked.fdb")], Path, "SYSDBA", null, null, Cancel);
                System.IO.File.Delete(File("checked.fdb"));
                Assert.True(check.ExitCode == 0 && check.Output.Count == 0, string.Join("\n", check.Output));
            }
            return result;
        }
        catch (UserException error)
        {
            // Only shown when the test fails, where the message alone does not say what Firebird said.
            TestContext.Current.TestOutputHelper?.WriteLine($"{error.Message}\n{error.Advice}");
            throw;
        }
        finally
        {
            if (source is not null) Assert.Equal(before, Hash(source));
            Assert.Empty(Directory.EnumerateDirectories(Path, "fireupdater-*"));
        }
    }

    /// <summary>Runs SQL with one engine's own isql, for making and damaging databases.</summary>
    public async Task Sql(string engine, string database, string sql, string user = "SYSDBA", string? create = null, int dialect = 3)
    {
        var text = create is null ? $"connect '{database}' user '{user}';\n{sql}" : $"set sql dialect {dialect};\ncreate database '{database}' user '{user}' {create};\n{sql}";
        await System.IO.File.WriteAllTextAsync(File("script.sql"), text + "\ncommit;\nexit;\n", Cancel);
        var result = await Tool.Run(new Engine(engine), "isql", ["-q", "-bail", "-ch", "UTF8", "-i", "script.sql"], Path, user, null, null, Cancel);
        // isql only says after which line it stopped.
        var line = result.Output.Select(message => message.StartsWith("After line ", StringComparison.Ordinal) ? int.Parse(message.Split(' ')[2]) : 0).DefaultIfEmpty().Max();
        Assert.True(result.ExitCode == 0, string.Join("\n", result.Output.Concat($"{text}\n".Split('\n').Skip(line - 1).Take(line == 0 ? 0 : 3))));
    }

    public async Task<string> Value(string engine, string database, string sql) => (await Values(engine, database, [sql]))[0];

    /// <summary>One value for each query. All in one process, because starting an engine takes far longer than a query.</summary>
    public async Task<List<string>> Values(string engine, string database, IEnumerable<string> queries) =>
        (await WorkerProcess.Run<List<string[]>>(new WorkerRequest(WorkerTask.Rows, engine, database) { Lines = [.. queries] }, Path, null, Cancel)).Select(row => row[0]).ToList();

    /// <summary>Everything in the folder, to prove that nothing was left behind.</summary>
    public IEnumerable<string> Contents => Directory.EnumerateFileSystemEntries(Path).Select(entry => System.IO.Path.GetFileName(entry)!).Where(name => name != "script.sql").Order();

    void IProgressView.Begin(string step) => Steps.Add(step);
    void IProgressView.Detail(string text, double done) { }
    void IProgressView.End(string summary) => Steps[^1] += ": " + summary;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { } // a stopped engine can hold a file for a moment; the temp folder is cleaned by Windows
    }
}
