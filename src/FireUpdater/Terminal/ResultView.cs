using Spectre.Console;

namespace FireUpdater.Terminal;

/// <summary>Shows problems and results as text.</summary>
internal static class ResultView
{
    private const int ItemsShown = 8;

    /// <param name="inReport">Whether a report will have the whole list. Without one, everything is shown.</param>
    public static void ShowProblems(IAnsiConsole console, IEnumerable<Problem> problems, bool inReport)
    {
        foreach (var problem in problems.OrderBy(problem => problem.Kind))
        {
            var (label, colour) = problem.Kind switch
            {
                ProblemKind.Blocks => ("Fix first", "red"),
                ProblemKind.NeedsAnswer => ("Question", "yellow"),
                ProblemKind.Automatic => ("Automatic", "green"),
                _ => ("Note", "blue"),
            };
            console.WriteLine();
            console.MarkupLine($"  [{colour}]{label}[/]  [bold]{Markup.Escape(problem.Title)}[/]");
            var shown = inReport ? ItemsShown : problem.Items.Count;
            foreach (var item in problem.Items.Take(shown)) Indented(console, item, 6);
            if (problem.Items.Count > shown) Indented(console, $"and {problem.Items.Count - ItemsShown:N0} more, listed in the report", 6);
            Indented(console, problem.Advice, 4);
        }
        console.WriteLine();
    }

    /// <param name="inReport">Whether a report will have the whole list. Without one, everything is shown.</param>
    public static void ShowDifferences(IAnsiConsole console, IReadOnlyCollection<Difference> differences, bool inReport)
    {
        Show(Severity.Error, 30, "");
        Show(Severity.Warning, 10, "Note: ");

        void Show(Severity severity, int most, string label)
        {
            var all = differences.Where(difference => difference.Severity == severity).ToList();
            var shown = inReport ? most : all.Count;
            foreach (var difference in all.Take(shown)) Indented(console, $"{label}{difference.What} {difference.Detail}", 4);
            if (all.Count > shown) Indented(console, $"{label}and {all.Count - shown:N0} more, listed in the report", 4);
        }
    }

    private static void Indented(IAnsiConsole console, string text, int indent) =>
        console.Write(new Padder(new Text(text.ReplaceLineEndings(" ")), new Padding(indent, 0, 0, 0)));
}
