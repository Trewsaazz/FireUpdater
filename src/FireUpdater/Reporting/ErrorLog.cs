namespace FireUpdater.Reporting;

/// <summary>Keeps the details of a mistake in this program, which help whoever corrects it and nobody else.</summary>
internal static class ErrorLog
{
    /// <summary>Writes the details to a file and returns what to tell the user about it.</summary>
    public static string Write(string details)
    {
        const string what = "This is a mistake in FireUpdater, not in your database, and the original is unchanged.";
        var file = Path.Combine(Path.GetTempPath(), $"fireupdater-error-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        try { File.AppendAllText(file, $"FireUpdater {typeof(ErrorLog).Assembly.GetName().Version}, {Environment.OSVersion}\n{details}\n"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return what; }
        return $"{what} Please report it with the details in {file}";
    }
}
