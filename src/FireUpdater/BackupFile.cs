namespace FireUpdater;

/// <summary>A file made by gbak. It is told by its first bytes, because people give backups any name.</summary>
internal sealed record BackupFile(string Path, int Format)
{
    /// <summary>
    /// The oldest engine shipped that reads this format. Firebird 2.0 reads what InterBase and Firebird 1.x wrote, and
    /// unlike every later version it takes names and comments that are in no known character set. Those are corrected later.
    /// </summary>
    public Engine Engine => Format switch
    {
        <= 7 => Engine.V20,
        <= 9 => Engine.V25,
        10 => Engine.V30,
        11 => Engine.V40,
        _ => throw new UserException($"{System.IO.Path.GetFileName(Path)} was made by a Firebird newer than 5.0 (backup format {Format}).", "Look for a newer FireUpdater."),
    };

    /// <summary>Null when the file is something else.</summary>
    public static BackupFile? Read(string path)
    {
        using var file = HeaderPage.OpenShared(path);
        var start = new byte[7];
        // The record that starts a backup (0), then its first attribute: the format (2), four bytes long.
        return file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && start is [0, 2, 4, var format, 0, 0, 0] ? new BackupFile(path, format) : null;
    }
}
