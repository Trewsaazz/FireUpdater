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

    public static void ShowDifferences(IAnsiConsole console, IReadOnlyCollection<Difference> differences)
    {
        foreach (var difference in differences.Where(difference => difference.Severity == Severity.Error).Take(30))
            Indented(console, $"{difference.What} {difference.Detail}", 4);
        foreach (var difference in differences.Where(difference => difference.Severity == Severity.Warning).Take(10))
            Indented(console, $"Note: {difference.What} {difference.Detail}", 4);
    }

    private static void Indented(IAnsiConsole console, string text, int indent) =>
        console.Write(new Padder(new Text(text.ReplaceLineEndings(" ")), new Padding(indent, 0, 0, 0)));
}
