namespace FireUpdater.Upgrading;

/// <summary>A private folder for temporary files, removed at the end whatever happens.</summary>
internal sealed class WorkArea : IDisposable
{
    public WorkArea(string parent)
    {
        if (!Directory.Exists(parent)) throw new UserException($"There is no folder {parent}.");
        AnsiPath.Encode(parent);
        try { Folder = Directory.CreateDirectory(Path.Combine(parent, $"fireupdater-{Guid.NewGuid():N}"[..20])).FullName; }
        catch (UnauthorizedAccessException) { throw new UserException($"There is no permission to write in {parent}.", "Choose another folder with --out or --work."); }
    }

    public string Folder { get; }

    public string File(string name) => Path.Combine(Folder, name);

    /// <summary>Stops before anything is written when the disk cannot hold the temporary files and the result.</summary>
    public void RequireSpace(long bytes)
    {
        var drive = new DriveInfo(Path.GetPathRoot(Folder)!);
        if (drive.AvailableFreeSpace < bytes)
            throw new UserException($"Not enough free space on {drive.Name}: this needs about {Words.Size(bytes)}, and {Words.Size(drive.AvailableFreeSpace)} is free.",
                "Free some space, or use --work with a folder on another disk.");
    }

    /// <summary>Copies a database in, marked read-only so that no engine writes to it. The original is only read.</summary>
    public async Task<string> Copy(string database, string name, HeaderPage header, CancellationToken cancel)
    {
        var copy = File(name);
        await using (var from = HeaderPage.OpenShared(database))
        await using (var to = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            await from.CopyToAsync(to, 4 << 20, cancel);
        HeaderPage.MakeCopyReadOnly(copy, header.OdsMajor);
        return copy;
    }

    public void Dispose()
    {
        // A process that was just stopped can hold its files for a moment.
        for (var attempt = 0; attempt < 20 && Directory.Exists(Folder); attempt++)
        {
            try { Directory.Delete(Folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Thread.Sleep(250); }
        }
    }
}

internal static class Words
{
    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        _ => $"{Math.Max(1, bytes >> 10)} KB",
    };

    public static string Count(long number, string one, string? many = null) => $"{number:N0} {(number == 1 ? one : many ?? one + "s")}";
}
