using System.Text.RegularExpressions;

namespace FireUpdater.Upgrading;

/// <summary>The source, the target and the temporary folder of one run, and the Firebird commands between them.</summary>
internal sealed partial class Session(UpgradeOptions options, WorkArea work, IProgressView view)
{
    /// <summary>More readers than this gain nothing on ordinary disks.</summary>
    public static readonly int Readers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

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
    public bool CanRepair { get; private set; }

    private const int RepairableOds = 11;

    /// <summary>Only between two files. On a server, a view that runs code could change something.</summary>
    public bool ReadViews { get; init; }

    /// <summary>The commands that give columns their formula back, which was taken out of the working copy.</summary>
    public List<string> Emptied { get; init; } = [];

    /// <summary>The same source, read with other answers.</summary>
    public Session With(UpgradeOptions changed) => new(changed, work, view)
    {
        SourceRequest = SourceRequest, SourceEngine = SourceEngine, Owner = Owner, SourcePageSize = SourcePageSize,
        CanRepair = CanRepair, Header = Header, ReadViews = ReadViews, Rows = Rows, Indexes = Indexes, Emptied = Emptied,
    };

    /// <summary>
    /// Brings a database file into the temporary folder, where everything else happens. A backup is restored there by the
    /// oldest engine that can, and a database of Firebird 1.x goes through a backup too: no engine shipped here reads it.
    /// </summary>
    public async Task TakeFile(string path, string name, CancellationToken cancel)
    {
        var copy = work.File(name);
        var backup = BackupFile.Read(path);
        Header = backup is null ? HeaderPage.Read(path) : null;
        if (Header is { OdsMajor: > 10 })
        {
            await work.Copy(path, name, Header, cancel);
        }
        else
        {
            Dictionary<string, long> written = [], restored = [];
            var original = Header;
            // Under a name that every gbak can take.
            var file = work.File("source.fbk");
            if (original is null) await work.Copy(path, "source.fbk", null, cancel);
            else
            {
                await work.Copy(path, "old.fdb", null, cancel);
                // This gbak takes a login only here. It is no secret: without a server nobody checks it.
                var read = await Tool.Run(Engine.V15, "gbak", ["-b", "-g", "-v", "-user", "SYSDBA", "-password", "none", work.File("old.fdb"), file], work.Folder, null, null, Follow(written), cancel);
                if (read.ExitCode != 0) throw new UserException("Firebird 1.5 could not read this database.", string.Join(Environment.NewLine, read.Problems.Take(20)));
                File.Delete(work.File("old.fdb"));
                backup = BackupFile.Read(file)!;
            }
            var isUnknown = false;
            var count = Follow(restored, hasIndexes: true);
            var unpacked = await Tool.Run(backup!.Engine, "gbak", ["-c", "-v", "-k", file, copy], work.Folder, null, null, line =>
            {
                // gbak goes on without what it does not know.
                isUnknown |= line.Contains("do not recognize", StringComparison.Ordinal);
                count(line);
            }, cancel, beforeRetry: () => File.Delete(copy));
            if (isUnknown) throw new UserException($"This backup holds something that {backup.Engine} does not know.", DamagedBackup);
            if (unpacked.Problems.Any(line => line.Contains("COLLATION", StringComparison.Ordinal) && line.Contains("is not installed", StringComparison.Ordinal)))
                throw new UserException($"{Checker.ForeignCollations(isServer: false).Title}.", Checker.ForeignCollations(isServer: false).Advice);
            // 2 means that the rows are in, but an index could not be built.
            if (unpacked.ExitCode != 0)
                throw new UserException($"{backup.Engine} could not restore this backup.", string.Join(Environment.NewLine, unpacked.Problems.Take(20))
                    + Environment.NewLine + (unpacked.ExitCode == 2 ? $"Restore it by hand with {backup.Engine}, correct those rows, and give that database to FireUpdater." : DamagedBackup));
            File.Delete(file);
            if (original is not null && written.Concat(restored).FirstOrDefault(table => written.GetValueOrDefault(table.Key) != restored.GetValueOrDefault(table.Key)) is { Key: { } table })
                throw new UserException($"Not every row of {table} arrived: Firebird 1.5 read {written.GetValueOrDefault(table):N0}, and {restored.GetValueOrDefault(table):N0} were restored.", FirebirdException.DamageAdvice);
            Header = HeaderPage.Read(copy);
            HeaderPage.MakeCopyReadOnly(copy, Header.OdsMajor);
        }
        UseCopy(Header!, name);
    }

    /// <summary>The working copy is there: made just now, or by a run that was interrupted.</summary>
    public void UseCopy(HeaderPage header, string name)
    {
        Header = header;
        SourceEngine = Engine.ForSource(header.Version);
        SourceRequest = new WorkerRequest(WorkerTask.Identify, SourceEngine.Version, work.File(name));
        CanRepair = header.OdsMajor == RepairableOds;
    }

    /// <summary>What the next steps want to know about the source.</summary>
    public void Know(Fingerprint source)
    {
        Owner = source.Owner is "" ? "SYSDBA" : source.Owner;
        SourcePageSize = source.PageSize;
        Rows = source.Tables.Sum(table => table.Rows);
        Indexes = source.Objects.Keys.Count(key => key.StartsWith("RDB$INDICES ", StringComparison.Ordinal));
    }

    /// <summary>Shows what gbak is at, and keeps the number of rows it names for each table.</summary>
    /// <param name="hasIndexes">The rows are only a part of the work, so no time can be given.</param>
    private Action<string> Follow(Dictionary<string, long> rows, bool hasIndexes = false)
    {
        var table = "";
        var indexes = 0;
        return line =>
        {
            const string index = "activating and creating deferred index ";
            if (line.StartsWith(Running.NoSign, StringComparison.Ordinal))
            {
                view.Detail(line);
                return;
            }
            if (TableLine().Match(line) is { Success: true } start) table = start.Groups[1].Value;
            else if (RowsLine().Match(line) is { Success: true } count) rows[table] = long.Parse(count.Groups[1].Value);
            else if (line.IndexOf(index, StringComparison.Ordinal) is >= 0 and var at)
            {
                view.Detail($"index {++indexes}{(Indexes > 0 ? $" of {Math.Max(indexes, Indexes)}" : "")}  {line[(at + index.Length)..].Trim()}");
                return;
            }
            else return;
            var part = Part(rows.Values.Sum());
            view.Detail(hasIndexes && part > 0 ? $"{part:P0} of the rows  {table}" : table, hasIndexes ? 0 : part);
        };
    }

    [GeneratedRegex(@"(?:writing|restoring) data for table (.+?)\s*$")]
    private static partial Regex TableLine();

    [GeneratedRegex(@"(\d+) records (?:written|restored)")]
    private static partial Regex RowsLine();

    /// <summary>Of the source when it is a file; null for one on a server.</summary>
    public HeaderPage? Header { get; private set; }

    /// <summary>Makes letters such as emoji whole in the working copy, so that gbak restores them.</summary>
    public async Task JoinLetters(Fingerprint source, CancellationToken cancel)
    {
        if (WithSplitLetters(source) is { Count: > 0 } lines) await Repair(WorkerTask.JoinLetters, lines, cancel);
    }

    /// <summary>Lets the new Firebird store them again in its own way, which is that of the original.</summary>
    public async Task SplitLetters(WorkerRequest target, Fingerprint source, CancellationToken cancel)
    {
        if (WithSplitLetters(source) is { Count: > 0 } lines) await Run<int>(target with { Task = WorkerTask.SplitLetters, Lines = lines }, cancel);
    }

    private static List<string> WithSplitLetters(Fingerprint source) =>
        source.Tables.Where(table => table.SplitLetters.Count > 0).Select(table => string.Join(WorkerRequest.Separator, [table.Name, .. table.SplitLetters.Keys])).ToList();

    /// <summary>Lets the new Firebird take what the old one let into columns: accented letters in ASCII, and more letters than declared.</summary>
    /// <param name="beforeCorrection">Leaves out those in UTF8: once they are longer, the engine refuses to read the text that is still wrong in them.</param>
    public async Task AdaptColumns(Fingerprint source, CancellationToken cancel, bool beforeCorrection = false)
    {
        if (!CanRepair) return;
        List<string> lines = [];
        // All in ASCII, because views and foreign keys bring them together.
        if (source.Tables.Any(table => table.AccentedAscii.Count > 0))
            lines.AddRange(source.Objects.Where(row => row.Key.StartsWith("RDB$RELATION_FIELDS ", StringComparison.Ordinal)).Select(row => row.Value["RDB$FIELD_SOURCE"]).Distinct()
                .Where(domain => source.Objects.GetValueOrDefault($"RDB$FIELDS {domain}")?.GetValueOrDefault("RDB$CHARACTER_SET_ID") == "2").Select(domain => $"{domain}{WorkerRequest.Separator}rdb$character_set_id = 0"));
        if (source.HasTooLongText(options.Target))
            lines.AddRange(source.NeededLengths().Where(domain => !beforeCorrection || source.Objects[$"RDB$FIELDS {domain.Key}"].GetValueOrDefault("RDB$CHARACTER_SET_ID") != "4").Select(domain => $"{domain.Key}{WorkerRequest.Separator}rdb$character_length = {domain.Value.Letters}, rdb$field_length = {domain.Value.Bytes}"));
        if (lines.Count > 0) await Repair(WorkerTask.RepairColumns, lines, cancel);
    }

    private async Task Repair(WorkerTask task, List<string> lines, CancellationToken cancel)
    {
        HeaderPage.MakeCopyWritable(SourceRequest.Database, Header!.OdsMajor);
        await Source<int>(task, cancel, request => request with { NameCharset = options.NameCharset, DataCharset = options.DataCharset, Lines = lines });
        HeaderPage.MakeCopyReadOnly(SourceRequest.Database, Header.OdsMajor);
    }

    public Task<T> Source<T>(WorkerTask task, CancellationToken cancel, Func<WorkerRequest, WorkerRequest>? change = null)
    {
        var request = SourceRequest with { Task = task };
        return Run<T>(change is null ? request : change(request), cancel);
    }

    public Task<T> Run<T>(WorkerRequest request, CancellationToken cancel) => WorkerProcess.Run<T>(request, work.Folder, Report, cancel);

    public async Task<Fingerprint> ReadSource(CancellationToken cancel)
    {
        if (options.EmptyLibraryColumns && CanRepair) await EmptyLibraryColumns(cancel);
        var source = CanRepair ? await ReadAndRepairNames(cancel) : await ReadSource(cancel, request => request);
        if (!CanRepair && await AdaptCollations(source, cancel) is > 0 and var adapted)
        {
            source = await ReadSource(cancel, request => request);
            source.AdaptedCollations = adapted;
        }
        var wrong = source.Tables.Where(table => table.RepairedText.Count > 0).Select(table => string.Join(WorkerRequest.Separator, [table.Name, .. table.RepairedText.Keys])).ToList();
        if (CanRepair && wrong.Count > 0 && source.MalformedNames.Count == 0 && source.TooLongNames.Count == 0 && source.Tables.All(table => table.MalformedText.Count == 0) && !source.HasIndexWithoutLibrary)
        {
            // Corrected text takes more bytes, and a full column would refuse it.
            await AdaptColumns(source, cancel, beforeCorrection: true);
            await Repair(WorkerTask.RepairText, wrong, cancel);
        }
        return source;
    }

    /// <summary>Without the library Firebird does not even open the table. The columns stay, with their type, and are NULL.</summary>
    private async Task EmptyLibraryColumns(CancellationToken cancel)
    {
        const string isNull = "cast(x'052D4C' as blob sub_type 0)"; // blr_version5, blr_null, blr_eoc
        var source = await ReadSource(cancel, request => request with { StructureOnly = true });
        // The commands are for a person, who needs the names as they will be. An answer about them comes first.
        if (source.MalformedNames.Count > 0) return;
        var users = LegacyFunctions.WithoutReplacement(source.Functions, options.Target).SelectMany(function => function.UsedBy).ToHashSet(StringComparer.Ordinal);
        var lines = new List<string>();
        foreach (var (key, row) in source.Objects.Where(row => row.Key.StartsWith("RDB$RELATION_FIELDS ", StringComparison.Ordinal)))
        {
            var names = key["RDB$RELATION_FIELDS ".Length..].Split(ObjectReader.Separator);
            // A formula without source cannot be given back.
            if (!users.Contains($"{ObjectReader.InColumn}{names[0]}.{names[1]}") || source.Objects[$"RDB$FIELDS {row["RDB$FIELD_SOURCE"]}"].GetValueOrDefault("RDB$COMPUTED_SOURCE") is not { } formula) continue;
            lines.Add($"{row["RDB$FIELD_SOURCE"]}{WorkerRequest.Separator}rdb$computed_blr = {isNull}, rdb$computed_source = '(null)'");
            Emptied.Add($"ALTER TABLE {Sql.Name(names[0], source.Dialect)} ALTER {Sql.Name(names[1], source.Dialect)} COMPUTED BY {formula.Trim()};");
        }
        if (lines.Count > 0) await Repair(WorkerTask.RepairColumns, lines, cancel);
    }

    /// <summary>Only in a working copy. A server has a library of its own, and its administrator has to do this there.</summary>
    private async Task<int> AdaptCollations(Fingerprint source, CancellationToken cancel)
    {
        if (options.Source.IsServer || source.ForeignCollations.Count == 0) return 0;
        await Repair(WorkerTask.RepairCollations, [], cancel);
        return source.ForeignCollations.Count;
    }

    private async Task<Fingerprint> ReadAndRepairNames(CancellationToken cancel)
    {
        // The structure is read as it was, and the rows after the repair: the engine cannot read a table whose own name
        // is wrong.
        var source = await ReadSource(cancel, request => request with { StructureOnly = true });
        source.AdaptedCollations = await AdaptCollations(source, cancel);
        // Nothing is touched while some of it cannot be read: another answer may follow.
        var isRepairable = source.MalformedNames.Count == 0 && source.TooLongNames.Count == 0;
        if (isRepairable && source.RepairedNames + source.SplitNames > 0) await Repair(WorkerTask.RepairNames, [], cancel);
        try
        {
            var repaired = await ReadSource(cancel, request => request);
            (source.Tables, source.Computed, source.Views, source.UnreadableTables, source.ImpossibleDates, source.UnreadableText) =
                (repaired.Tables, repaired.Computed, repaired.Views, repaired.UnreadableTables, repaired.ImpossibleDates, repaired.UnreadableText);
            source.ForeignCollations = repaired.ForeignCollations;
            source.RowsAreMissing = !isRepairable && repaired.UnreadableTables.Count > 0 || repaired.ForeignCollations.Count > 0;
            // The code was read with its old names in it. What the repair made of them is what the result must have.
            if (source.RepairedNames + source.SplitNames > 0)
                foreach (var (key, row) in source.Objects)
                    if (repaired.Objects.TryGetValue(key, out var after))
                        foreach (var column in source.CodeColumns.Where(row.ContainsKey))
                            if (after.TryGetValue(column, out var code)) row[column] = code;
            var damage = !isRepairable || repaired.UnreadableTables.Count > 0 ? [] : Comparer.Compare(source, repaired, []).Where(difference => difference.Severity == Severity.Error).ToList();
            if (damage.Count > 0)
                throw new UserException("The names in this database could not be corrected without changing something else.", string.Join(Environment.NewLine, damage.Take(20).Select(difference => $"{difference.What}: {difference.Detail}")));
        }
        catch (FirebirdException) when (!isRepairable) { source.RowsAreMissing = true; }
        return source;
    }

    public Task<Fingerprint> ReadSource(CancellationToken cancel, Func<WorkerRequest, WorkerRequest> change) =>
        Source<Fingerprint>(WorkerTask.Fingerprint, cancel, request =>
            change(request with { NameCharset = options.NameCharset, DataCharset = options.DataCharset, OnlyWrongText = CanRepair, Threads = Readers, Views = ReadViews }));

    /// <param name="local">A file in the temporary folder, which needs no login.</param>
    public WorkerRequest Target(string database, bool local) => new(WorkerTask.Fingerprint, options.Target.Version, database,
        local ? null : options.TargetUser ?? options.User, local ? null : options.TargetPassword ?? options.Password) { Threads = Readers };

    /// <summary>How much there is to do, once the source was read.</summary>
    public long Rows { get; set; }
    public int Indexes { get; set; }

    private double Part(long rows) => Rows == 0 ? 0 : Math.Min(1, (double)rows / Rows);

    private void Report(string step, long rows) => view.Detail(rows > 0 ? $"{step}, {rows:N0}" : step, Part(rows));

    /// <summary>
    /// True once gbak said that it created the result on the server, so what is there is ours to remove. Never set for
    /// the trial in the temporary folder: that would let a refused run delete a database that was there before.
    /// </summary>
    private bool _createdOnServer;

    /// <summary>Removes an unfinished result from a server. Files need nothing: they are in the temporary folder.</summary>
    /// <param name="reason">Why it stays unfinished, which is told as well when the server does not remove it.</param>
    public async Task DropTarget(WorkerRequest target, Exception reason)
    {
        if (!_createdOnServer) return;
        await File.WriteAllTextAsync(work.File("drop.sql"), "drop database;\n");
        var result = await Tool.Run(options.Target, "isql", ["-q", "-bail", "-nodbtriggers", "-i", "drop.sql", target.Database], work.Folder, target.User, target.Password, null, CancellationToken.None);
        if (result.ExitCode == 0) return;
        var left = $"An incomplete database is left on the server. Delete it there: {target.Database}";
        throw reason is OperationCanceledException ? new UserException("Stopped.", left, ExitCodes.Cancelled) : new UserException(reason.Message, $"{UserException.AdviceFor(reason)}{Environment.NewLine}{left}".Trim());
    }


    /// <summary>At least 8 KB, and more when a column that is made longer needs it for its index: a key takes up to a quarter of a page.</summary>
    private int PageSize(Fingerprint source)
    {
        var page = Math.Max(SourcePageSize, 8192);
        if (!CanRepair || !source.HasTooLongText(options.Target)) return page;
        var longest = source.LongestWidenedKey();
        while (page < (options.Target.IsAtLeast(Engine.V40) ? 32768 : 16384) && page / 4 < longest) page *= 2;
        return page;
    }

    public sealed record ConvertResult(bool Created, bool HasInactiveIndexes, List<string> Messages);

    /// <summary>Creates the database in the new version: the old version's gbak writes a backup, and the new one's restores it at the same time.</summary>
    public async Task<ConvertResult> Convert(Fingerprint source, string database, bool structureOnly, CancellationToken cancel)
    {
        // -g: no garbage collection, which would only slow it down. -nodbtriggers: a trigger on connect can write a log,
        // which a read-only copy refuses, or turn the connection down.
        List<string> backup = ["-b", "-g", "-nodbtriggers"];
        if (structureOnly) backup.Add("-m");
        backup.AddRange([SourceRequest.Database, "stdout"]);

        var isServer = !structureOnly && options.Output is { IsServer: true };
        // -mode: the working copy is marked read-only, and that must not carry over. -k: no shadow, which gbak would
        // write where the source has its own.
        List<string> restore = ["-c", "-v", "-k", "-mode", "read_write"];
        // Small pages limit how long an index key can be, and 8 KB is the default since Firebird 3.0.
        var pageSize = structureOnly ? 8192 : PageSize(source);
        if (structureOnly || SourcePageSize != pageSize) restore.AddRange(["-p", $"{pageSize}"]);
        if (structureOnly) restore.Add("-m");
        if (options.NameCharset is not null && !CanRepair) restore.AddRange(["-fix_fss_metadata", options.NameCharset]);
        if (options.DataCharset is not null && !CanRepair) restore.AddRange(["-fix_fss_data", options.DataCharset]);
        // Not -par: with several writers the rows end up in another order, and programs that read without ORDER BY show that.
        // Indexes are built in parallel all the same, by a setting in the engine's firebird.conf.
        restore.AddRange(["stdin", database]);
        var target = Target(database, local: !isServer);
        var follow = Follow([], hasIndexes: true);

        var adapted = options.Target.IsAtLeast(Engine.V40) ? source.Functions.Where(function => LegacyFunctions.IsStandard(function) && LegacyFunctions.IsBuiltIn(function) && function.UsedBy.Count > 0) : [];
        var (written, restored) = await Tool.RunJoined(
            new Tool.Command(SourceEngine, "gbak", backup, SourceRequest.User, SourceRequest.Password, null),
            new Tool.Command(options.Target, "gbak", restore, isServer ? target.User : Owner, target.Password, line =>
            {
                if (isServer && line.Contains("created database ", StringComparison.Ordinal)) _createdOnServer = true;
                follow(line);
            }),
            work.Folder, (from, to) => LegacyFunctions.CallBuiltIns(from, to, adapted), cancel, beforeRetry: () => { if (!isServer) File.Delete(work.File(database)); });
        // By itself gbak ends with 0, 1 or 2. Any other end says nothing about the database.
        if (written is { ExitCode: < 0 or > 2 }) throw WorkerProcess.Stopped(SourceEngine.Version, written.ExitCode);

        if (written is { ExitCode: not 0 })
            throw new UserException("Firebird could not back up the database.", string.Join(Environment.NewLine, [.. written.Problems.Take(20), .. written.Problems.Any(FirebirdException.TellsDamage) ? [FirebirdException.DamageAdvice] : Array.Empty<string>()]));
        if (restored.ExitCode is < 0 or > 2) throw WorkerProcess.Stopped(options.Target.Version, restored.ExitCode);
        // 2 means that the data is in, but an index could not be built.
        return new ConvertResult(restored.ExitCode is 0 or 2, restored.ExitCode == 2, restored.Problems.Take(50).ToList());
    }

    /// <summary>The version of the format was read before, so a newer Firebird is not the reason.</summary>
    public const string DamagedBackup = "The backup is probably damaged, or its end is missing. Use another backup, or the database it was made from.";

    public int SourcePageSize { get; set; } = 8192;

    /// <summary>Puts the built-in versions in place of the old standard functions, and returns their names.</summary>
    public async Task<List<string>> ReplaceFunctions(WorkerRequest target, Fingerprint source, CancellationToken cancel)
    {
        var standard = source.Functions.Where(LegacyFunctions.IsStandard).ToList();
        if (standard.Count == 0 || !options.Target.IsAtLeast(Engine.V40)) return [];
        await File.WriteAllTextAsync(work.File("functions.sql"), LegacyFunctions.Script(options.Target, standard), cancel);
        var result = await Tool.Run(options.Target, "isql", ["-q", "-bail", "-nodbtriggers", "-i", "functions.sql", target.Database], work.Folder, target.User, target.Password, null, cancel);
        if (result.ExitCode != 0) throw new UserException("The old library functions could not be replaced.", string.Join(Environment.NewLine, result.Output.Take(20)));

        // Functions whose name is a built-in one today are called as that. The dead declarations go first, so that the
        // replacements reach the built-in functions. Those that use CEIL come last, for the old database can have its own.
        var builtIn = standard.Where(LegacyFunctions.IsBuiltIn).ToList();
        var drops = builtIn.Select(function => $"drop function {Sql.Quote(function.Name)}");
        var replacements = standard.Select(function => LegacyFunctions.Replacement(function)).OfType<string>().OrderBy(replacement => replacement.Contains("ceil(", StringComparison.Ordinal));
        StillCalled.Clear();
        foreach (var failure in await Run<List<string>>(target with { Task = WorkerTask.Execute, Lines = [.. drops, .. replacements] }, cancel))
        {
            // Firebird refuses to drop a function that some code still calls: a call that could not be adapted.
            var function = standard.Find(function => failure.StartsWith($"drop function {Sql.Quote(function.Name)}:", StringComparison.Ordinal) || failure.StartsWith($"alter function {Sql.Quote(function.Name)} ", StringComparison.Ordinal));
            StillCalled.Add(function ?? throw new UserException("The old library functions could not be replaced.", failure));
        }
        return standard.Except(StillCalled).Where(function => LegacyFunctions.CanReplace(function, options.Target)).Select(function => function.Name).ToList();
    }

    /// <summary>Functions that could not be replaced because of the code that calls them.</summary>
    public List<ExternalFunction> StillCalled { get; } = [];
}
