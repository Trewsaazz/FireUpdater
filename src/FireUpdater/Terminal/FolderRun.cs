using System.Text.RegularExpressions;
using FireUpdater.Reporting;
using Spectre.Console;

namespace FireUpdater.Terminal;

/// <summary>Upgrades or checks every database in a folder. One failure does not stop the others.</summary>
internal static partial class FolderRun
{
    private static readonly string[] Extensions = [".fdb", ".gdb", ".ib", ".fb"];

    /// <summary>The databases in a folder, without what earlier runs of this program left next to them.</summary>
    internal static List<string> Find(string folder, string suffix)
    {
        var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true })
            // The usual names are taken as they are, so that a file nobody may read is reported and not skipped.
            .Where(file => Extensions.Contains(Path.GetExtension(file).ToLowerInvariant()) || HeaderPage.IsDatabase(file))
            .Where(file => !file.EndsWith(".not-identical.fdb", StringComparison.OrdinalIgnoreCase) && !Leftover().IsMatch(Path.GetRelativePath(folder, file)))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        var names = files.Select(file => Path.ChangeExtension(file, null)).Concat(files).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A result for another version counts as one when what it was made from is there. Otherwise it is a database.
        return files.Where(file => Path.ChangeExtension(file, null) is var name && !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && !(Result().IsMatch(name) && names.Contains(name[..^5]))).ToList();
    }

    [GeneratedRegex(@"(^|\\)fireupdater-[0-9a-f]{8}\\", RegexOptions.IgnoreCase)]
    private static partial Regex Leftover();

    [GeneratedRegex(@"\.fb(30|40|50)$", RegexOptions.IgnoreCase)]
    private static partial Regex Result();

    /// <param name="sources">A folder, or several folders and files.</param>
    /// <param name="output">Another folder for the results, for a single source folder.</param>
    /// <param name="ask">
    /// With a person at the keyboard: every database is checked first and every question asked, so that the long work
    /// needs nobody. Without it, a database with a question is left for later.
    /// </param>
    /// <param name="confirm">Asked in between, with the number of databases that can be upgraded and roughly how long that takes.</param>
    public static async Task<int> Run(string[] sources, string? output, UpgradeOptions options, bool checkOnly, IProgressView view, CancellationToken cancel,
        Func<CharsetQuestion, string?>? ask = null, Func<int, TimeSpan, bool>? confirm = null)
    {
        if (output is not null && Location.Parse(output).IsServer)
            throw new UserException("The databases of a folder go to a folder, not to a server.", "Give a folder with --out and copy the results to the server, or upgrade them one by one with --out SERVER:PATH.");
        if (File.Exists(output)) throw new UserException($"{output} is a file.", "Give a folder for the results with --out.");
        var suffix = $".fb{options.Target.Version.Replace(".", "")}";
        var isJson = view is JsonView;
        var items = sources.Select(Path.GetFullPath).SelectMany(source => Directory.Exists(source)
                ? Find(source, suffix).Select(file => (Root: source, File: file)) : [(Root: Path.GetDirectoryName(source)!, File: source)])
            .DistinctBy(item => item.File).Select(item =>
            {
                var name = Path.GetRelativePath(item.Root, item.File);
                var result = Path.Combine(output is null ? item.Root : Path.GetFullPath(output), Path.GetDirectoryName(name)!, Path.GetFileNameWithoutExtension(item.File) + suffix + ".fdb");
                return new FolderItem(name, options with { Source = new Location(null, item.File), Output = checkOnly ? null : new Location(null, result) });
            }).ToList();
        // sales.fdb and sales.gdb would get the same result, and the second would pass for done.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(_ => !checkOnly).OrderBy(item => !item.Name.EndsWith(".fdb", StringComparison.OrdinalIgnoreCase)))
            if (item.Options.Output!.Path is var usual && (File.Exists(usual) && !Report.IsFrom(usual, item.Options.Source.Path) || !taken.Add(usual)))
                item.Options = item.Options with { Output = new Location(null, Path.Combine(Path.GetDirectoryName(usual)!, item.Options.Source.DisplayName + suffix + ".fdb")) };
        if (items.Count == 0) throw new UserException($"There are no databases in {string.Join(", ", sources)}.", "FireUpdater looks at the content of every file. Backups are upgraded one by one.");

        // A result gets its name only after it was verified, so a file with that name is finished.
        foreach (var item in items.Where(item => File.Exists(item.Options.Output?.Path))) item.Outcome = "already done";
        if (ask is not null)
        {
            await Each(async item =>
            {
                var upgrader = new Upgrader(item.Options, view) { Ask = ask };
                var found = await upgrader.Check(cancel);
                item.Options = upgrader.Options with { Output = item.Options.Output };
                item.Estimate = found.Duration + found.Estimate;
                if (found.IsBlocked) Finish(item, found);
            });
            var ready = items.Where(item => item.Outcome is "").ToList();
            if (ready.Count == 0 || confirm?.Invoke(ready.Count, Together(ready)) == false) return End();
        }
        await Each(async item =>
        {
            if (!checkOnly) Directory.CreateDirectory(Path.GetDirectoryName(item.Options.Output!.Path)!);
            var upgrader = new Upgrader(item.Options, view);
            Finish(item, checkOnly ? await upgrader.Check(cancel) : await upgrader.Upgrade(cancel));
        });
        return End();

        static TimeSpan Together(List<FolderItem> items) => TimeSpan.FromSeconds(items.Sum(item => item.Estimate.TotalSeconds));

        async Task Each(Func<FolderItem, Task> work)
        {
            foreach (var item in items.Where(item => item.Outcome is ""))
            {
                if (isJson) JsonView.Write(new { database = item.Options.Source.Path });
                else
                {
                    AnsiConsole.WriteLine();
                    AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(item.Name)}[/]");
                }
                try { await work(item); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    if (error is not (UserException or FirebirdException or IOException or UnauthorizedAccessException)) ErrorLog.Write(error.ToString());
                    (item.Outcome, item.Code) = (error.Message.Split('\n')[0].Trim(), ExitCodes.Failed);
                    var advice = UserException.AdviceFor(error);
                    if (!string.IsNullOrEmpty(advice)) item.ToDo.Add(advice);
                    if (isJson) JsonView.Error(error.Message, advice, ExitCodes.Failed);
                    else
                    {
                        (view as ConsoleView)?.Interrupt();
                        AnsiConsole.MarkupLine($"  [red]{Markup.Escape(error.Message)}[/]");
                    }
                }
            }
        }

        void Finish(FolderItem item, UpgradeResult done)
        {
            var toDo = done.Problems.Where(problem => problem.Kind is ProblemKind.Blocks or ProblemKind.NeedsAnswer).ToList();
            item.Version = done.SourceVersion;
            item.Code = Runner.Code(done);
            if (!done.IsBlocked) item.Estimate = done.Duration + done.Estimate;
            item.Outcome = done switch
            {
                { Verified: true } => "upgraded, identical",
                { Output: not null } => "not identical",
                { IsBlocked: true } => "needs you first",
                _ => "can be upgraded",
            };
            if (isJson)
            {
                Runner.Show(view, done);
                return;
            }
            if (done.Output is not null) item.Report = Runner.WriteReport(done);
            else if (done.IsBlocked)
            {
                item.ToDo.AddRange(toDo.Select(problem => problem.Title));
                ResultView.ShowProblems(AnsiConsole.Console, toDo, inReport: false);
            }
        }

        int End()
        {
            var worst = items.Max(item => item.Code);
            if (isJson)
            {
                JsonView.Write(new { databases = items.Select(item => new { path = item.Options.Source.Path, sourceVersion = item.Version, outcome = item.Outcome, code = item.Code }), code = worst });
                return worst;
            }
            var summary = new Table().Border(TableBorder.Simple).AddColumns("Database", "Was", "Outcome");
            foreach (var item in items)
            {
                var colour = item.Code switch { ExitCodes.Done => "green", ExitCodes.NeedsDecision => "yellow", _ => "red" };
                summary.AddRow(Markup.Escape(item.Name), item.Version, $"[{colour}]{Markup.Escape(item.Outcome is "" ? "not started" : item.Outcome)}[/]");
            }
            AnsiConsole.WriteLine();
            AnsiConsole.Write(summary);
            if (checkOnly && items.Any(item => item.Code == ExitCodes.Done)) AnsiConsole.WriteLine($"  Upgrading these takes roughly {Words.Duration(Together(items))} on this computer.");
            if (items.All(item => item.Report is null)) return worst;
            AnsiConsole.Write("  Report        ");
            try { Runner.WritePath(Report.WriteFolder(Path.GetFullPath(output ?? (Directory.Exists(sources[0]) ? sources[0] : Path.GetDirectoryName(Path.GetFullPath(sources[0]))!)), options.Target, items)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AnsiConsole.WriteLine($"could not be written: {error.Message}"); }
            return worst;
        }
    }
}
