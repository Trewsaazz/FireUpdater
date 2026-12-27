using System.Text.Json;

namespace FireUpdater.Upgrading;

/// <summary>
/// What a run needs to go on after it was killed or the power failed. It lies in the temporary folder, beside the files it
/// is about. The comparison at the end is never taken from here: it runs in full, whatever happened before.
/// </summary>
/// <param name="Key">What the run was about. Another source, or the same one changed since, starts from the beginning.</param>
/// <param name="Replaced">The library functions that were replaced, once the database is converted; null before that.</param>
internal sealed record SavePoint(string Key, string? NameCharset, string? DataCharset, HeaderPage Header, Fingerprint Source, UpgradeResult Result, List<string>? Replaced)
{
    public const string Name = "progress.json";

    public static string KeyFor(UpgradeOptions options) => JsonSerializer.Serialize(new
    {
        program = typeof(SavePoint).Module.ModuleVersionId, // any other build may compare in another way
        files = HeaderPage.FilesOf(options.Source.Path).Select(path => new FileInfo(path)).Select(file => new { file.FullName, file.Length, file.LastWriteTimeUtc }),
        options.Target.Version, output = options.Output!.Path, options.NameCharset, options.DataCharset, options.EmptyLibraryColumns,
    });

    public static bool IsIn(WorkArea work) => File.Exists(work.File(Name));

    /// <summary>Null when there is none, or when it is about something else.</summary>
    public static SavePoint? Read(WorkArea work, UpgradeOptions options)
    {
        if (!IsIn(work)) return null;
        try
        {
            return JsonSerializer.Deserialize<SavePoint>(File.ReadAllText(work.File(Name))) is { } point && point.Key == KeyFor(options)
                && File.Exists(work.File(point.Replaced is null ? "source.fdb" : "target.fdb")) ? point : null;
        }
        catch (JsonException) { return null; } // of another version
    }

    /// <summary>The databases reach the disk first. Without that, a power cut could leave this file and lose what it tells about.</summary>
    public void Write(WorkArea work)
    {
        foreach (var database in new[] { "source.fdb", "target.fdb" }.Select(work.File).Where(File.Exists))
            using (var file = new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) file.Flush(flushToDisk: true);
        using (var file = File.Create(work.File(Name + ".part")))
        {
            JsonSerializer.Serialize(file, this);
            file.Flush(flushToDisk: true);
        }
        File.Move(work.File(Name + ".part"), work.File(Name), overwrite: true);
    }
}
