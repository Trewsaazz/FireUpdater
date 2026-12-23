using Spectre.Console;

namespace FireUpdater.Terminal;

/// <summary>Asks a question that Ctrl+C can end.</summary>
internal static class Prompts
{
    /// <summary>Set once, at the start of the program.</summary>
    public static CancellationToken Cancel { get; set; }

    public static T Ask<T>(IPrompt<T> prompt)
    {
        try { return prompt.ShowAsync(AnsiConsole.Console, Cancel).GetAwaiter().GetResult(); }
        finally
        {
            Cancel.ThrowIfCancellationRequested();
        }
    }
}
