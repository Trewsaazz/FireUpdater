namespace FireUpdater.Upgrading;

/// <summary>The source, the target and the temporary folder of one run, and the Firebird commands between them.</summary>
internal sealed class Session(UpgradeOptions options, WorkArea work, IProgressView view)
{
    /// <summary>More readers than this gain nothing on ordinary disks.</summary>
    private static readonly int Readers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

    public WorkArea Work => work;

    /// <summary>How to reach the source: the working copy, or the server.</summary>
    public WorkerRequest SourceRequest { get; set; } = null!;

    public Engine SourceEngine { get; set; } = null!;

    /// <summary>Whoever restores a database becomes its owner, so the restore runs under the old owner's name.</summary>
    public string Owner { get; set; } = "SYSDBA";

    /// <summary>
    /// True when the source is a working copy in which text can be corrected, before gbak sees it. Only the 2.5 engine lets
    /// its system tables be written. A shadow of the original is safe: the engine gives it up when the file it opens is
    /// not the one the shadow was made for.
    /// </summary>
    public bool CanRepair { get; set; }

    public const int RepairableOds = 11;

    /// <summary>The same source, read with other answers.</summary>
    public Session With(UpgradeOptions changed) => new(changed, work, view)
    {
        SourceRequest = SourceRequest, SourceEngine = SourceEngine, Owner = Owner, SourcePageSize = SourcePageSize,
        CanRepair = CanRepair,
    };

    private async Task Repair(WorkerTask task, List<string> lines, CancellationToken cancel)
    {
        HeaderPage.MakeCopyWritable(SourceRequest.Database, RepairableOds);
        await Source<int>(task, cancel, request => request with { NameCharset = options.NameCharset, DataCharset = options.DataCharset, Lines = lines });
        HeaderPage.MakeCopyReadOnly(SourceRequest.Database, RepairableOds);
    }

    public Task<T> Source<T>(WorkerTask task, CancellationToken cancel, Func<WorkerRequest, WorkerRequest>? change = null)
    {
        var request = SourceRequest with { Task = task };
        return Run<T>(change is null ? request : change(request), cancel);
    }

    public Task<T> Run<T>(WorkerRequest request, CancellationToken cancel) => WorkerProcess.Run<T>(request, work.Folder, Report, cancel);

    public async Task<Fingerprint> ReadSource(CancellationToken cancel)
    {
        var source = CanRepair ? await ReadAndRepairNames(cancel) : await ReadSource(cancel, request => request);
        var wrong = source.Tables.Where(table => table.RepairedText.Count > 0).Select(table => string.Join('\t', [table.Name, .. table.RepairedText.Keys])).ToList();
        if (CanRepair && wrong.Count > 0 && source.Tables.All(table => table.MalformedText.Count == 0)) await Repair(WorkerTask.RepairText, wrong, cancel);
        return source;
    }

    private async Task<Fingerprint> ReadAndRepairNames(CancellationToken cancel)
    {
        // The structure is read as it was, and the rows after the repair: the engine cannot read a table whose own name
        // is wrong.
        var source = await ReadSource(cancel, request => request with { StructureOnly = true });
        // Nothing is touched while some of it cannot be read: another answer may follow.
        var isRepairable = source.MalformedNames.Count == 0 && source.TooLongNames.Count == 0;
        if (isRepairable && source.RepairedNames > 0) await Repair(WorkerTask.RepairNames, [], cancel);
        try
        {
            var repaired = await ReadSource(cancel, request => request);
            (source.Tables, source.Computed) = (repaired.Tables, repaired.Computed);
            // The code was read with its old names in it. What the repair made of them is what the result must have.
            if (source.RepairedNames > 0)
                foreach (var (key, row) in source.Objects)
                    if (repaired.Objects.TryGetValue(key, out var after))
                        foreach (var column in source.CodeColumns.Where(row.ContainsKey))
                            if (after.TryGetValue(column, out var code)) row[column] = code;
            var damage = !isRepairable ? [] : Comparer.Compare(source, repaired, []).Where(difference => difference.Severity == Severity.Error).ToList();
            if (damage.Count > 0)
                throw new UserException("The names in this database could not be corrected without changing something else.", string.Join(Environment.NewLine, damage.Take(20).Select(difference => $"{difference.What}: {difference.Detail}")));
        }
        catch (FirebirdException) when (!isRepairable) { source.RowsAreMissing = true; }
        return source;
    }

    public Task<Fingerprint> ReadSource(CancellationToken cancel, Func<WorkerRequest, WorkerRequest> change) =>
        Source<Fingerprint>(WorkerTask.Fingerprint, cancel, request =>
            change(request with { NameCharset = options.NameCharset, DataCharset = options.DataCharset, OnlyWrongText = CanRepair, Threads = Readers }));

    /// <param name="local">A file in the temporary folder, which needs no login.</param>
    public WorkerRequest Target(string database, bool local) => new(WorkerTask.Fingerprint, options.Target.Version, database,
        local ? null : options.TargetUser ?? options.User, local ? null : options.TargetPassword ?? options.Password) { Threads = Readers };

    private void Report(string step, long rows) => view.Detail(rows > 0 ? $"{step}, {rows:N0}" : step);

    /// <summary>
    /// True once gbak said that it created the result on the server, so what is there is ours to remove. Never set for
    /// the trial in the temporary folder: that would let a refused run delete a database that was there before.
    /// </summary>
    private bool _createdOnServer;

    /// <summary>Removes an unfinished result from a server. Files need nothing: they are in the temporary folder.</summary>
    public async Task DropTarget(WorkerRequest target)
    {
        if (!_createdOnServer) return;
        await File.WriteAllTextAsync(work.File("drop.sql"), "drop database;\n");
        var result = await Tool.Run(options.Target, "isql", ["-q", "-bail", "-nodbtriggers", "-i", "drop.sql", target.Database], work.Folder, target.User, target.Password, null, CancellationToken.None);
        if (result.ExitCode != 0) throw new UserException($"The unfinished database {target.Database} could not be removed.", "It is incomplete. Delete it on the server.");
    }

    /// <summary>gbak's progress lines name the table it is at.</summary>
    private void ReportTable(string line)
    {
        const string writing = "writing data for table ", restoring = "restoring data for table ", index = "activating and creating deferred index ";
        foreach (var start in new[] { writing, restoring, index })
            if (line.IndexOf(start, StringComparison.Ordinal) is >= 0 and var at) view.Detail((start == index ? "index " : "") + line[(at + start.Length)..].Trim());
    }

    public async Task Backup(string file, bool structureOnly, CancellationToken cancel)
    {
        // -g: no garbage collection, which would only slow it down. -nodbtriggers: a trigger on connect can write a log,
        // which a read-only copy refuses, or turn the connection down.
        List<string> arguments = ["-b", "-g", "-v", "-nodbtriggers"];
        if (structureOnly) arguments.Add("-m");
        arguments.AddRange([SourceRequest.Database, file]);
        var result = await Tool.Run(SourceEngine, "gbak", arguments, work.Folder, SourceRequest.User, SourceRequest.Password, ReportTable, cancel);
        if (result.ExitCode != 0) throw new UserException("Firebird could not back up the database.", string.Join(Environment.NewLine, result.Problems.Take(20)));
    }

    public sealed record RestoreResult(bool Created, bool HasInactiveIndexes, List<string> Messages);

    public async Task<RestoreResult> Restore(string file, string database, bool structureOnly, CancellationToken cancel)
    {
        var isServer = !structureOnly && options.Output is { IsServer: true };
        // -mode: the working copy is marked read-only, and that must not carry over. -k: no shadow, which gbak would
        // write where the source has its own.
        List<string> arguments = ["-c", "-v", "-k", "-mode", "read_write"];
        // Small pages limit how long an index key can be, and 8 KB is the default since Firebird 3.0.
        if (structureOnly || SourcePageSize < 8192) arguments.AddRange(["-p", "8192"]);
        if (structureOnly) arguments.Add("-m");
        if (options.NameCharset is not null && !CanRepair) arguments.AddRange(["-fix_fss_metadata", options.NameCharset]);
        if (options.DataCharset is not null && !CanRepair) arguments.AddRange(["-fix_fss_data", options.DataCharset]);
        if (options.Target == Engine.V50 && !isServer) arguments.AddRange(["-par", Math.Clamp(Environment.ProcessorCount, 1, 8).ToString()]);
        arguments.AddRange([file, database]);
        var target = Target(database, local: !isServer);
        var result = await Tool.Run(options.Target, "gbak", arguments, work.Folder, isServer ? target.User : Owner, target.Password, line =>
        {
            if (isServer && line.Contains("created database ", StringComparison.Ordinal)) _createdOnServer = true;
            ReportTable(line);
        }, cancel, beforeRetry: () => { if (!isServer) File.Delete(work.File(database)); });
        // 2 means that the data is in, but an index could not be built.
        return new RestoreResult(result.ExitCode is 0 or 2, result.ExitCode == 2, result.Problems.Take(50).ToList());
    }

    public int SourcePageSize { get; set; } = 8192;

    /// <summary>Puts the built-in versions in place of the old standard functions, and returns their names.</summary>
    public async Task<List<string>> ReplaceFunctions(WorkerRequest target, Fingerprint source, CancellationToken cancel)
    {
        var standard = source.Functions.Where(LegacyFunctions.IsStandard).ToList();
        if (standard.Count == 0 || !options.Target.IsAtLeast(Engine.V40)) return [];
        await File.WriteAllTextAsync(work.File("functions.sql"), LegacyFunctions.Script(options.Target, standard), cancel);
        var result = await Tool.Run(options.Target, "isql", ["-q", "-bail", "-nodbtriggers", "-i", "functions.sql", target.Database], work.Folder, target.User, target.Password, null, cancel);
        if (result.ExitCode != 0) throw new UserException("The old library functions could not be replaced.", string.Join(Environment.NewLine, result.Output.Take(20)));

        // What Firebird's script leaves out: mostly functions whose name is a built-in function today. The dead
        // declarations go first, so that the replacements reach the built-in functions.
        var builtIn = standard.Where(LegacyFunctions.IsBuiltIn).ToList();
        var drops = builtIn.Select(function => $"drop function {Sql.Quote(function.Name)}");
        var replacements = standard.Select(function => LegacyFunctions.Replacement(function, options.Target)).OfType<string>();
        StillCalled.Clear();
        foreach (var failure in await Run<List<string>>(target with { Task = WorkerTask.Execute, Lines = [.. drops, .. replacements] }, cancel))
        {
            // Firebird refuses to drop a function that some code still calls: a call that could not be adapted.
            var function = builtIn.Find(function => failure.StartsWith($"drop function {Sql.Quote(function.Name)}:", StringComparison.Ordinal));
            StillCalled.Add(function ?? throw new UserException("The old library functions could not be replaced.", failure));
        }
        return standard.Except(StillCalled).Where(function => LegacyFunctions.CanReplace(function, options.Target)).Select(function => function.Name).ToList();
    }

    /// <summary>Functions that could not be replaced because of the code that calls them.</summary>
    public List<ExternalFunction> StillCalled { get; } = [];

    /// <summary>Prepares a backup for a version without the old libraries.</summary>
    public Task AdaptBackup(string file, Fingerprint source, CancellationToken cancel) => options.Target.IsAtLeast(Engine.V40)
        ? LegacyFunctions.CallBuiltIns(work.File(file), source.Functions.Where(function => LegacyFunctions.IsStandard(function) && LegacyFunctions.IsBuiltIn(function) && function.UsedBy.Count > 0), cancel)
        : Task.CompletedTask;
}
