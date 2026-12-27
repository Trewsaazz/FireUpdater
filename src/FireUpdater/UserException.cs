namespace FireUpdater;

/// <summary>Something the user can act on: what happened, and what to do about it.</summary>
internal sealed class UserException(string message, string? advice = null, int exitCode = ExitCodes.Failed) : Exception(message)
{
    public string? Advice => advice;
    public int ExitCode => exitCode;

    /// <summary>What to do about any error, when that is known.</summary>
    public static string? AdviceFor(Exception error) => error is Firebird.FirebirdException firebird ? firebird.Advice : (error as UserException)?.Advice;
}

internal static class ExitCodes
{
    public const int Done = 0, Failed = 1, NeedsDecision = 3, NotIdentical = 4, Cancelled = 130;
}
