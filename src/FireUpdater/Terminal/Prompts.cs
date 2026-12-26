using Spectre.Console;

namespace FireUpdater.Terminal;

/// <summary>Asks a question that Ctrl+C can end.</summary>
internal static class Prompts
{
    /// <summary>Set once, at the start of the program.</summary>
    public static CancellationToken Cancel { get; set; }

    public static T Ask<T>(IPrompt<T> prompt)
    {
        if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected)
            throw new UserException("There is a question to answer, and no keyboard to answer it with.", "In a script, use the commands: fireupdater --help");
        try { return prompt.ShowAsync(AnsiConsole.Console, Cancel).GetAwaiter().GetResult(); }
        finally
        {
            Cancel.ThrowIfCancellationRequested();
        }
    }
}
