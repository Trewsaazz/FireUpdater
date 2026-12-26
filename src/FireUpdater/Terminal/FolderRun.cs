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
            .Where(file => Extensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
            .Where(file => !file.EndsWith(".not-identical.fdb", StringComparison.OrdinalIgnoreCase) && !Leftover().IsMatch(Path.GetRelativePath(folder, file)))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        var names = files.Select(file => Path.ChangeExtension(file, null)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A result for another version counts as one when what it was made from is there. Otherwise it is a database.
        return files.Where(file => Path.ChangeExtension(file, null) is var name && !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && !(Result().IsMatch(name) && names.Contains(name[..^5]))).ToList();
    }

    [GeneratedRegex(@"(^|\\)fireupdater-[0-9a-f]{8}\\", RegexOptions.IgnoreCase)]
    private static partial Regex Leftover();

    [GeneratedRegex(@"\.fb(30|40|50)$", RegexOptions.IgnoreCase)]
    private static partial Regex Result();

    /// <param name="sources">A folder, or several folders and files.</param>
    /// <param name="output">Another folder for the results, for a single source folder.</param>
    public static async Task<int> Run(string[] sources, string? output, UpgradeOptions options, bool checkOnly, IProgressView view, CancellationToken cancel)
    {
        var suffix = $".fb{options.Target.Version.Replace(".", "")}";
        var files = sources.Select(Path.GetFullPath).SelectMany(source => Directory.Exists(source)
            ? Find(source, suffix).Select(file => (Root: source, File: file)) : [(Root: Path.GetDirectoryName(source)!, File: source)]).DistinctBy(item => item.File).ToList();
        if (files.Count == 0) throw new UserException($"There are no databases in {string.Join(", ", sources)}.", $"FireUpdater looks for files that end in {string.Join(", ", Extensions)}.");

        var summary = new Table().Border(TableBorder.Simple).AddColumns("Database", "Was", "Outcome");
        var worst = ExitCodes.Done;
        foreach (var (root, file) in files)
        {
            var name = Path.GetRelativePath(root, file);
            var result = Path.Combine(output is null ? root : Path.GetFullPath(output), Path.GetDirectoryName(name)!, Path.GetFileNameWithoutExtension(file) + suffix + ".fdb");
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(name)}[/]");
            if (!checkOnly && File.Exists(result))
            {
                // The result gets its name only after it was verified, so a file with that name is finished.
                summary.AddRow(Markup.Escape(name), "", "already done");
                AnsiConsole.WriteLine("  already done");
                continue;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(result)!);
                var upgrader = new Upgrader(options with { Source = new Location(null, file), Output = checkOnly ? null : new Location(null, result) }, view);
                var done = checkOnly ? await upgrader.Check(cancel) : await upgrader.Upgrade(cancel);
                if (done.Output is not null) Runner.WriteReport(done);
                else if (done.IsBlocked) ResultView.ShowProblems(AnsiConsole.Console, done.Problems.Where(problem => problem.Kind is ProblemKind.Blocks or ProblemKind.NeedsAnswer), inReport: false);
                var (outcome, code) = done switch
                {
                    { Verified: true } => ("[green]upgraded, identical[/]", ExitCodes.Done),
                    { Output: not null } => ("[red]not identical[/]", ExitCodes.NotIdentical),
                    { IsBlocked: true } => ("[yellow]needs you first[/]", ExitCodes.NeedsDecision),
                    _ => ("[green]can be upgraded[/]", ExitCodes.Done),
                };
                summary.AddRow(Markup.Escape(name), done.SourceVersion, outcome);
                worst = Math.Max(worst, code);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (error is not (UserException or FirebirdException or IOException or UnauthorizedAccessException)) ErrorLog.Write(error.ToString());
                (view as ConsoleView)?.Interrupt();
                AnsiConsole.MarkupLine($"  [red]{Markup.Escape(error.Message)}[/]");
                summary.AddRow(Markup.Escape(name), "", $"[red]{Markup.Escape(error.Message.Split('\n')[0].Trim())}[/]");
                worst = Math.Max(worst, ExitCodes.Failed);
            }
        }
        AnsiConsole.WriteLine();
        AnsiConsole.Write(summary);
        return worst;
    }
}
