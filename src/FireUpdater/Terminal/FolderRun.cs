using FireUpdater.Reporting;
using Spectre.Console;

namespace FireUpdater.Terminal;

/// <summary>Upgrades or checks every database in a folder. One failure does not stop the others.</summary>
internal static class FolderRun
{
    private static readonly string[] Extensions = [".fdb", ".gdb", ".ib", ".fb"];

    public static async Task<int> Run(string folder, string? output, UpgradeOptions options, bool checkOnly, IProgressView view, CancellationToken cancel)
    {
        folder = Path.GetFullPath(folder);
        var suffix = $".fb{options.Target.Version.Replace(".", "")}";
        var target = output is null ? folder : Path.GetFullPath(output);
        var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true })
            .Where(file => Extensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
            // Earlier results sit next to their sources, and must not be taken for new work.
            .Where(file => !Path.GetFileNameWithoutExtension(file).EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".not-identical.fdb", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) throw new UserException($"There are no databases in {folder}.", $"FireUpdater looks for files that end in {string.Join(", ", Extensions)}.");

        var summary = new Table().Border(TableBorder.Simple).AddColumns("Database", "Was", "Outcome");
        var worst = ExitCodes.Done;
        foreach (var file in files)
        {
            var name = Path.GetRelativePath(folder, file);
            var result = Path.Combine(target, Path.GetDirectoryName(name)!, Path.GetFileNameWithoutExtension(file) + suffix + ".fdb");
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
                if (done.Output is not null) Report.Write(done, Path.ChangeExtension(done.Output.Path, null));
                else if (done.IsBlocked) ResultView.ShowProblems(AnsiConsole.Console, done.Problems.Where(problem => problem.Kind is ProblemKind.Blocks or ProblemKind.NeedsAnswer));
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
            catch (Exception error) when (error is UserException or FirebirdException or IOException)
            {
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
