using System.Text.RegularExpressions;

namespace FireUpdater.Upgrading;

/// <summary>A database file on this machine, or a path (or alias) on a Firebird server.</summary>
internal sealed partial record Location(string? Host, string Path)
{
    public bool IsServer => Host is not null;

    /// <summary>The name in the form Firebird's client takes.</summary>
    public string Connection => IsServer ? $"{Host}:{Path}" : Path;

    public string DisplayName => System.IO.Path.GetFileName(Path.TrimEnd('/', '\\').Replace('/', '\\'));

    public static Location Parse(string text)
    {
        text = text.Trim().Trim('"');
        if (text == "") throw new UserException("No database was given.", "Give a file, a folder, or SERVER:PATH.");
        // The long form of a Windows path, which .NET no longer needs and Firebird does not know.
        if (text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) text = @"\\" + text[8..];
        else if (text.StartsWith(@"\\?\", StringComparison.Ordinal)) text = text[4..];
        if (Url().Match(text) is { Success: true } url)
            return new Location(url.Groups["host"].Value + (url.Groups["port"].Success ? "/" + url.Groups["port"].Value : ""), url.Groups["path"].Value);
        // One letter before the colon is a drive, more is a server.
        if (Server().Match(text) is { Success: true } server)
            return new Location(server.Groups["host"].Value, server.Groups["path"].Value);
        return new Location(null, System.IO.Path.GetFullPath(text));
    }

    public override string ToString() => Connection;

    [GeneratedRegex(@"^inet[46]?://(?<host>\[[^\]]+\]|[^:/]+)(:(?<port>\w+))?/(?<path>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"^(?<host>(\[[^\]]+\]|[^:/\\\[\]]{2,})(/\w+)?):(?<path>.+)$")]
    private static partial Regex Server();
}
