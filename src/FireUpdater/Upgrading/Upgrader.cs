
namespace FireUpdater.Upgrading;

/// <summary>Runs an upgrade, or only its checks, from start to end.</summary>
internal sealed class Upgrader(UpgradeOptions options, IProgressView view)
{
    /// <summary>
    /// Asked when text was stored without a character set. Returns the answer, or null to stop. Without this the run
    /// ends with the question in its result.
    /// </summary>
    public Func<CharsetQuestion, string?>? Ask { get; init; }

    /// <summary>Asked after the check and before the long work. Returns false to stop there.</summary>
    public Func<UpgradeResult, bool>? Confirm { get; init; }

    private UpgradeOptions _options = options;

    /// <summary>With the answers that were given.</summary>
    public UpgradeOptions Options => _options;

    public Task<UpgradeResult> Check(CancellationToken cancel) => Run(checkOnly: true, cancel);

    public Task<UpgradeResult> Upgrade(CancellationToken cancel) => Run(checkOnly: false, cancel);

    private async Task<UpgradeResult> Run(bool checkOnly, CancellationToken cancel)
    {
        _clock.Restart();
        var result = new UpgradeResult { Source = _options.Source, Target = _options.Target.Version };
        var output = _options.Output ?? DefaultOutput(_options);
        if (!checkOnly) RequireNewOutput(output);
        _options = _options with { Output = output };

        var folder = _options.WorkFolder ?? (output.IsServer || checkOnly || !WorkArea.IsUsable(Path.GetDirectoryName(output.Path)!) ? WorkArea.Temp : Path.GetDirectoryName(output.Path)!);
        using var awake = Running.KeepAwake();
        // What a server holds can have changed since, and what is on one cannot be taken over.
        var betweenFiles = !checkOnly && !_options.Source.IsServer && !output.IsServer;
        SavePoint? saved = null;
        var freed = WorkArea.RemoveLeftovers(folder, left => betweenFiles && (saved = SavePoint.Read(left, _options)) is not null, out var interrupted);
        if (freed > 0)
        {
            view.Begin("Clean up");
            view.End($"{Words.Size(freed)} that an interrupted run had left");
        }
        using var work = interrupted ?? new WorkArea(folder);
        // The result goes there in the end, and that would be late to hear that nothing can be written.
        if (!checkOnly && !output.IsServer && Path.GetDirectoryName(output.Path)! is var place && place != folder) new WorkArea(place, forFirebird: false).Dispose();
        if (saved is not null)
        {
            result = saved.Result;
            _options = _options with { NameCharset = saved.NameCharset, DataCharset = saved.DataCharset };
        }
        _before = result.Duration;
        var session = new Session(_options, work, view) { ReadViews = betweenFiles };
        try
        {
            if (saved is not null)
            {
                view.Begin("Continue");
                _key = saved.Key;
                session.UseCopy(saved.Header, "source.fdb");
                session.Know(saved.Source);
                if (saved.Replaced is null)
                {
                    File.Delete(work.File("target.fdb"));
                    RequireSpace(work, output, new FileInfo(work.File("source.fdb")).Length, new FileInfo(work.File("source.fdb")).Length * 3 / 2);
                }
                view.End($"an interrupted run had {(saved.Replaced is null ? "read and checked" : "converted")} the database");
                await ConvertAndVerify(session, work, result, saved.Source, output, saved.Replaced, cancel);
                return result;
            }
            await Open(session, work, result, checkOnly, cancel);

            view.Begin("Read");
            var start = _clock.Elapsed;
            var source = await session.ReadSource(cancel);
            var reading = _clock.Elapsed - start;
            session.Know(source);
            Describe(result, source);
            if (_options.Source.IsServer && !checkOnly) RequireSpace(work, output, source.SizeInBytes, source.SizeInBytes * 3 / 2);
            view.End(source.RowsAreMissing ? "the structure" : $"{Words.Count(result.Tables, "table")}, {Words.Count(result.Rows, "row")}");

            (source, session) = await FindProblems(session, work, result, source, cancel);
            // Measured on a million short rows and on 300 MB of blobs: what follows takes two to three times as long as reading.
            if (!result.IsBlocked) result.Estimate = TimeSpan.FromSeconds(1) + reading * 2.5;
            if (checkOnly || result.IsBlocked || Confirm?.Invoke(result) == false) return result;

            await session.JoinLetters(source, cancel);
            await session.AdaptColumns(source, cancel);
            try { await ConvertAndVerify(session, work, result, source, output, null, cancel); }
            catch (Exception error) when (output.IsServer)
            {
                await session.DropTarget(session.Target(output.Connection, local: false), error);
                throw;
            }
            return result;
        }
        finally
        {
            result.Duration = Elapsed;
        }
    }

    private readonly System.Diagnostics.Stopwatch _clock = new();
    private TimeSpan _before;

    /// <summary>With what an interrupted run had taken.</summary>
    private TimeSpan Elapsed => _before + _clock.Elapsed;

    /// <summary>What the run is about, taken before the source is read, so that a change during the run counts too.</summary>
    private string _key = "";

    public static Location DefaultOutput(UpgradeOptions options)
    {
        var name = Path.GetFileNameWithoutExtension(options.Source.DisplayName) + $".fb{options.Target.Version.Replace(".", "")}.fdb";
        return new Location(null, options.Source.IsServer ? Path.GetFullPath(name) : Path.Combine(Path.GetDirectoryName(options.Source.Path)!, name));
    }

    private static void RequireNewOutput(Location output)
    {
        if (output.IsServer) return; // gbak itself refuses to replace a database
        // The result gets its name last, and that is too late to hear that Windows does not allow it.
        var name = Path.GetFileName(output.Path);
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Length > 240 || output.Path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new UserException($"\"{name}\" cannot be the name of the new file.", name.Length > 240 ? "It is too long. Choose a shorter one with --out." : "Windows does not allow it. Choose another one with --out.");
        // The second is where a result goes that turns out not to be identical.
        foreach (var file in new[] { output.Path, NotIdentical(output) })
            if (Path.Exists(file)) throw new UserException($"{file} already exists.", "Choose another name with --out, or move that file away. FireUpdater never replaces a file.");
        if (!Directory.Exists(Path.GetDirectoryName(output.Path))) throw new UserException($"There is no folder {Path.GetDirectoryName(output.Path)}.", "Create it first, or choose another place with --out.");
    }

    private static string NotIdentical(Location output) => Path.ChangeExtension(output.Path, ".not-identical.fdb");

    private static void RequireSpace(WorkArea work, Location output, long result, long temporary)
    {
        work.RequireSpace(temporary);
        if (!output.IsServer && Path.GetDirectoryName(output.Path)! is var folder && !work.IsOnSameDisk(folder)) WorkArea.RequireSpace(folder, result * 3 / 2, "--out");
    }

    /// <summary>Finds out what the source is and makes it readable without touching it.</summary>
    private async Task Open(Session session, WorkArea work, UpgradeResult result, bool checkOnly, CancellationToken cancel)
    {
        if (_options.Source.IsServer)
        {
            view.Begin("Connect");
            var request = new WorkerRequest(WorkerTask.Identify, Engine.V50.Version, _options.Source.Connection, _options.User, _options.Password);
            var identity = await session.Run<Identity>(request, cancel);
            result.SourceVersion = Engine.VersionIn(identity.EngineVersion);
            RequireUpgrade(result.SourceVersion);
            session.SourceEngine = Engine.ForSource(result.SourceVersion);
            session.SourceRequest = request with { Engine = session.SourceEngine.Version };
            if (identity.Connections > 0)
                result.Problems.Add(new Problem(ProblemKind.Attention, $"{Words.Count(identity.Connections, "other connection is", "other connections are")} using the database", identity.OtherUsers.Distinct().ToList(),
                    "What they change from now on may be missing in the result. Upgrade when nobody is working, and stop using the old database afterwards."));
            view.End($"Firebird {result.SourceVersion} on {_options.Source.Host}");
            await RequireTargetServer(session, checkOnly, cancel);
            return;
        }

        var backup = BackupFile.Read(_options.Source.Path);
        var header = backup is null ? HeaderPage.Read(_options.Source.Path) : null;
        var isOld = header?.OdsMajor == 10;
        view.Begin(backup is null ? "Copy" : "Unpack");
        result.SourceVersion = backup?.Engine.Version ?? header!.Version;
        RequireUpgrade(result.SourceVersion);
        await RequireTargetServer(session, checkOnly, cancel);
        var files = HeaderPage.FilesOf(_options.Source.Path);
        _key = SavePoint.KeyFor(_options);
        var size = files.Sum(file => new FileInfo(file).Length);
        // The copy, a result that is a little larger, and room to sort its keys. A check needs no result.
        void RequireRoom(long database, long present)
        {
            if (checkOnly) work.RequireSpace((isOld ? database * 3 : database * 3 / 2) + (64 << 20) - present);
            else RequireSpace(work, _options.Output!, database, (isOld ? database * 3 : database * 5 / 2) - present);
        }
        RequireRoom(size, 0);
        await session.TakeFile(_options.Source.Path, "source.fdb", cancel);
        if (backup is not null)
        {
            // How much a backup unpacks to is only known now.
            size = new FileInfo(work.File("source.fdb")).Length;
            RequireRoom(size, size);
            result.Problems.Add(new Problem(ProblemKind.Attention, "This is a backup, not a database", [], $"{backup.Engine} restored it first, and the comparison starts from there. Whatever the backup itself left out cannot be noticed."));
        }
        if (files.Length > 1)
            result.Problems.Add(new Problem(ProblemKind.Attention, $"This database is split over {files.Length} files", [.. files], "The new one is a single file, because no version since 2.0 needs more. Check that these are the files you mean."));
        if (isOld)
            result.Problems.Add(new Problem(ProblemKind.Attention, $"This is a Firebird {result.SourceVersion} database", [],
                "Firebird 1.5 made a backup of it and 2.0 restored that, with the same number of rows in every table. The comparison of the contents starts from there."));
        view.End($"Firebird {result.SourceVersion}, {Words.Size(size)}");
    }

    private void RequireUpgrade(string version)
    {
        if (version == _options.Target.Version)
            throw new UserException($"This database is already Firebird {version}.", $"Every {version}.x server opens it as it is. To move to {_options.Target.Release}, only the server has to be updated.");
        if (string.CompareOrdinal(version, _options.Target.Version) > 0)
            throw new UserException($"This database is already Firebird {version}.", $"Choose a version above it. FireUpdater does not go back to an older version.");
    }

    private async Task RequireTargetServer(Session session, bool checkOnly, CancellationToken cancel)
    {
        if (_options.Output is not { IsServer: true } output) return;
        var login = session.Target(output.Connection, local: false);
        var version = await session.Run<string>(login with { Task = WorkerTask.ServerVersion, Database = output.Host! }, cancel);
        if (!version.Contains($"V{_options.Target.Version}.", StringComparison.Ordinal))
            throw new UserException($"The server {output.Host} runs {version}, not {_options.Target}.", "Choose the version the server runs with --to.");
        var exists = true;
        try { await session.Run<Identity>(login with { Task = WorkerTask.Identify }, cancel); }
        catch (Exception error) when (error is FirebirdException or UserException) { exists = false; } // or something is there that this server cannot open
        if (exists) throw new UserException($"{output} already exists.", "Choose another name with --out. FireUpdater never replaces a database.");
        if (checkOnly) return;
        // Not to be cancelled halfway, which would leave the empty database there.
        try { await session.Run<bool>(login with { Task = WorkerTask.TryToCreate }, CancellationToken.None); }
        catch (FirebirdException error)
        {
            throw new UserException($"The server cannot create {output}.", $"{error.Message}{Environment.NewLine}The folder has to exist on the server, the server must be allowed to write there, and nothing with that name may be there: FireUpdater never replaces a file. Choose another place or name with --out.");
        }
    }

    /// <summary>A later question is only about the columns that the answers before could not read. The others keep theirs.</summary>
    private string Join(CharsetQuestion question, string answer) =>
        _options.DataCharset is not { } before ? answer
        : string.Join(';', [before, .. answer.Contains('=') ? [answer] : question.Columns.Select(column => $"{column}={answer}")]);

    private async Task<(Fingerprint, Session)> FindProblems(Session session, WorkArea work, UpgradeResult result, Fingerprint source, CancellationToken cancel)
    {
        var known = result.Problems;
        while (true)
        {
            view.Begin("Check");
            result.Problems = [.. known, .. await new Checker(session, _options, source).Run(cancel)];
            var blocks = result.Problems.Count(problem => problem.Kind == ProblemKind.Blocks);
            var questions = result.Problems.Where(problem => problem.Kind == ProblemKind.NeedsAnswer).ToList();
            var others = result.Problems.Count - blocks - questions.Count;
            view.End(blocks > 0 ? $"{Words.Count(blocks, "problem")} must be fixed first" : questions.Count > 0 ? "a question to answer first" : others > 0 ? $"can be upgraded, {Words.Count(others, "remark")}" : "no problems");
            if (blocks > 0 || questions.Count == 0 || Ask is null) return (source, session);

            foreach (var question in questions.Select(problem => problem.Question!))
            {
                if (Ask(question) is not { } charset) return (source, session);
                _options = question.AboutNames ? _options with { NameCharset = charset } : _options with { DataCharset = Join(question, charset) };
            }
            // Read again: names and text now have another meaning.
            session = session.With(_options);
            File.Delete(work.File("trial.fdb"));
            view.Begin("Read");
            var repairedBefore = source.MalformedNames.Count == 0 && source.TooLongNames.Count == 0 ? source.RepairedNames : 0;
            var namesBefore = repairedBefore > 0 ? source.CorrectedNames : [];
            source = await session.ReadSource(cancel);
            source.RepairedNames += repairedBefore; // the working copy keeps what an earlier answer corrected
            source.CorrectedNames.UnionWith(namesBefore);
            Describe(result, source);
            view.End("again, with that character set");
        }
    }

    /// <param name="replaced">The library functions that an interrupted run had replaced in the converted database; null to convert it.</param>
    private async Task ConvertAndVerify(Session session, WorkArea work, UpgradeResult result, Fingerprint source, Location output, List<string>? replaced, CancellationToken cancel)
    {
        var database = output.IsServer ? output.Connection : work.File("target.fdb");
        var target = session.Target(database, local: !output.IsServer);

        void Save(List<string>? done)
        {
            // Only between files is there something to go on from.
            if (!session.ReadViews) return;
            result.Duration = Elapsed;
            try { new SavePoint(_key, _options.NameCharset, _options.DataCharset, session.Header!, source, result, done).Write(work); }
            catch (IOException) { } // the run does not depend on it
        }

        if (replaced is null)
        {
            Save(null);
            view.Begin("Convert");
            var converted = await session.Convert(source, database, structureOnly: false, cancel);
            if (!converted.Created) throw new UserException($"{_options.Target} could not restore the database.", string.Join(Environment.NewLine, converted.Messages.Take(20)));
            view.End("done");

            view.Begin("Repair");
            if (source.RepairedNames > 0)
                result.Repairs.Add($"{Words.Count(source.RepairedNames, "name, comment or piece of code", "names, comments and pieces of code")} corrected from {_options.NameCharset}");
            var texts = source.Tables.Sum(table => table.RepairedText.Values.Sum());
            if (texts > 0) result.Repairs.Add($"{Words.Count(texts, "text", "texts")} in tables corrected from {_options.DataCharset!.Replace(";", ", ")}");
            var freed = source.Tables.Sum(table => table.AccentedAscii.Count);
            if (freed > 0 && session.CanRepair) result.Repairs.Add($"{Words.Count(freed, "column", "columns")} in ASCII with accented letters set to no character set");
            if (session.Emptied.Count > 0) result.Repairs.Add($"{Words.Count(session.Emptied.Count, "column")} emptied, as you asked");
            if (source.AdaptedCollations > 0) result.Repairs.Add($"{Words.Count(source.AdaptedCollations, "Unicode collation")} taken over from another version of the ICU library");
            var widened = source.Tables.Sum(table => table.TooLongText.Count);
            if (session.CanRepair && source.HasTooLongText(_options.Target)) result.Repairs.Add($"{Words.Count(widened, "column")} made as long as the text in {(widened == 1 ? "it" : "them")}");
            if (converted.HasInactiveIndexes)
            {
                var online = await Tool.Run(_options.Target, "gfix", ["-online", database], work.Folder, target.User, target.Password, null, cancel);
                if (online.ExitCode != 0) throw new UserException("The restored database could not be brought online.", string.Join(Environment.NewLine, online.Output));
            }
            await session.SplitLetters(target, source, cancel);
            replaced = await session.ReplaceFunctions(target, source, cancel);
            if (replaced.Count > 0) result.Repairs.Add($"{Words.Count(replaced.Count, "old library function")} replaced");
            await BuildIndexes(session, target, result, source, cancel);
            view.End(result.Repairs.Count == 0 ? "nothing to repair" : string.Join(", ", result.Repairs));

            Save(replaced);
        }

        view.Begin("Verify");
        // Whatever a view does when it is opened, it cannot change the result.
        var ods = output.IsServer ? 0 : HeaderPage.Read(database).OdsMajor;
        if (!output.IsServer) HeaderPage.MakeCopyReadOnly(database, ods);
        var after = await session.Run<Fingerprint>(target with { Views = session.ReadViews }, cancel);
        result.Differences = Comparer.Compare(source, after, replaced);
        await FindColumns(session, target, result, source, cancel);
        result.Verified = result.Differences.All(difference => difference.Severity != Severity.Error);
        var wrong = result.Differences.Where(difference => difference.Severity == Severity.Error).Select(difference => difference.What).ToHashSet(StringComparer.Ordinal);
        result.TableRows = source.Tables.Select(table => new TableRows(table.Name, table.Rows, !wrong.Contains($"Table {table.Name}"))).ToList();
        if (!result.Verified && _options.Source.IsServer) await ExplainByChanges(session, result, source, cancel);
        view.End(result.Verified ? $"{Words.Count(result.Tables, "table")}, {Words.Count(result.Rows, "row")}, all identical" : $"NOT identical: {Words.Count(wrong.Count, "difference")}");

        if (output.IsServer)
        {
            result.Output = output;
            return;
        }
        if (session.Header is not { ReadOnly: true }) HeaderPage.MakeCopyWritable(database, ods);
        // A result that did not pass is kept for a look, under a name nobody will mistake for the upgraded database.
        var final = result.Verified ? output.Path : NotIdentical(output);
        cancel.ThrowIfCancellationRequested();
        var taken = new UserException($"{final} already exists.", "Move that file away and run this again.");
        if (File.Exists(final)) throw taken;
        try { await work.Publish(database, final, cancel); }
        catch (IOException) when (File.Exists(final)) { throw taken; } // another run was a moment faster
        result.Output = new Location(null, final);
    }

    /// <summary>Reads the source again. When others changed it in the meantime, that is why the result differs.</summary>
    private static async Task ExplainByChanges(Session session, UpgradeResult result, Fingerprint source, CancellationToken cancel)
    {
        Fingerprint now;
        try { now = await session.ReadSource(cancel); }
        catch (Exception error) when (error is FirebirdException or UserException) { return; } // what was found out is worth more than this
        var changed = Comparer.Compare(source, now, []).Where(difference => difference.Severity == Severity.Error).Select(difference => difference.What).Distinct().ToList();
        if (changed.Count > 0)
            result.Differences.Add(new Difference(Severity.Warning, "The original", $"was changed by others during the run: {string.Join(", ", changed.Take(10))}{(changed.Count > 10 ? $" and {changed.Count - 10:N0} more" : "")}. That explains differences. Run this again when nobody is working. To try it while people work, make a backup with the server's gbak, and upgrade the backup."));
    }

    /// <summary>Builds the indexes the restore left out because their function was not there yet.</summary>
    private static async Task BuildIndexes(Session session, WorkerRequest target, UpgradeResult result, Fingerprint source, CancellationToken cancel)
    {
        var restored = await session.Run<Fingerprint>(target with { StructureOnly = true }, cancel);
        static bool IsActive(SortedDictionary<string, string> index) => index.GetValueOrDefault("RDB$INDEX_INACTIVE", "0") == "0";
        var missing = source.Objects.Where(row => row.Key.StartsWith("RDB$INDICES ", StringComparison.Ordinal) && IsActive(row.Value))
            .Where(row => restored.Objects.TryGetValue(row.Key, out var now) && !IsActive(now)).ToList();
        if (missing.Count == 0) return;
        // Foreign keys come last, because they need the primary key they point to.
        var statements = missing.OrderBy(row => row.Value.ContainsKey("RDB$FOREIGN_KEY")).Select(row => $"ALTER INDEX {Sql.Name(row.Value["RDB$INDEX_NAME"], source.Dialect)} ACTIVE").ToList();
        var failures = await session.Run<List<string>>(target with { Task = WorkerTask.Execute, Lines = statements }, cancel);
        if (failures.Count > 0)
            result.Problems.Add(new Problem(ProblemKind.Attention, $"{Words.Count(failures.Count, "index", "indexes")} could not be built", failures.Select(text => text.ReplaceLineEndings(" ")).ToList(),
                "The rows are all there, but they break the index's own rule, usually with duplicates or a missing parent row, or the new version cannot calculate what the index is made of. Correct those rows, or drop the index, in the original and run this again."));
        if (failures.Count < missing.Count) result.Repairs.Add($"{Words.Count(missing.Count - failures.Count, "index", "indexes")} rebuilt");
    }

    /// <summary>For tables that differ, says in which columns.</summary>
    private static async Task FindColumns(Session session, WorkerRequest target, UpgradeResult result, Fingerprint source, CancellationToken cancel)
    {
        var names = source.Tables.Select(table => table.Name).Where(name => result.Differences.Any(difference => difference.What == $"Table {name}")).ToList();
        if (names.Count == 0) return;
        WorkerRequest Only(WorkerRequest request) => request with { PerColumn = true, OnlyTables = names };
        var before = (await session.ReadSource(cancel, Only)).Tables.ToDictionary(table => table.Name);
        var after = (await session.Run<Fingerprint>(Only(target), cancel)).Tables.ToDictionary(table => table.Name);
        result.Differences = result.Differences.Select(difference =>
        {
            var name = names.Find(name => difference.What == $"Table {name}");
            if (name is null || !before.TryGetValue(name, out var then) || !after.TryGetValue(name, out var now)) return difference;
            var columns = then.ColumnHashes!.Where(column => now.ColumnHashes!.GetValueOrDefault(column.Key) != column.Value).Select(column => column.Key).ToList();
            return columns.Count == 0 ? difference : difference with { Detail = $"{difference.Detail}, in {string.Join(", ", columns)}" };
        }).ToList();
    }

    private static void Describe(UpgradeResult result, Fingerprint source)
    {
        foreach (var row in source.Objects.Values)
            foreach (var (column, value) in row)
                if (value is not null && (column.EndsWith("_NAME", StringComparison.Ordinal) || column is "RDB$USER" or "RDB$GRANTOR" or "RDB$FOREIGN_KEY")) result.Names.Add(value);
        result.Names.UnionWith(source.Tables.Select(table => table.Name));
        result.Tables = source.Tables.Count;
        result.Rows = source.Tables.Sum(table => table.Rows);
        result.SourceDescription = $"{Words.Size(source.SizeInBytes)}, character set {source.Charset}, dialect {source.Dialect}";
    }


}
