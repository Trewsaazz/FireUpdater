using System.Buffers.Binary;

namespace FireUpdater;

/// <summary>
/// The first page of a database file, read without opening the database: opening can write to the file.
/// Layouts are from src/jrd/ods.h of Firebird 2.5, 3.0, 4.0 and 5.0.
/// </summary>
internal sealed record HeaderPage(int OdsMajor, int OdsMinor, int PageSize, int Dialect, bool ReadOnly)
{
    private const int FlagsOffset = 42;
    private const int ActiveShadow = 0x1, CryptInProgress = 0x4, Encrypted = 0x40, BackupMask = 0xC00, ShutdownMask = 0x1080;

    public string Version => (OdsMajor, OdsMinor) switch
    {
        (10, 0) => "1.0",
        (10, _) => "1.5",
        (11, 0) => "2.0",
        (11, 1) => "2.1",
        (11, _) => "2.5",
        (12, _) => "3.0",
        (13, 0) => "4.0",
        _ => "5.0",
    };

    public string Ods => $"{OdsMajor}.{OdsMinor}";

    private static int ReadOnlyFlag(int ods) => ods <= 11 ? 0x200 : 0x20;

    /// <summary>Whether a file looks like a database, also one that a server has open.</summary>
    public static bool IsDatabase(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            var page = new byte[20];
            return file.ReadAtLeast(page, page.Length, throwOnEndOfStream: false) == page.Length && page[0] == 1 && IsPageSize(BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(16)))
                && (BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(18)) & 0x7FFF) is >= 8 and <= 20;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private const string ThroughServer = "Let FireUpdater read it through that server: fireupdater upgrade SERVER:DATABASE.";

    private static bool IsPageSize(int size) => size is 1024 or 2048 or 4096 or 8192 or 16384 or 32768;

    public static HeaderPage Read(string path)
    {
        using var file = OpenShared(path);
        var page = new byte[1024];
        if (file.ReadAtLeast(page, page.Length, throwOnEndOfStream: false) < page.Length || page[0] != 1)
            throw NotADatabase(path);

        ushort At(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(offset));
        var pageSize = At(16);
        var raw = At(18);
        var major = raw & 0x7FFF;
        if (!IsPageSize(pageSize)) throw NotADatabase(path);
        if (raw == 0 && At(SequenceOffset) > 0)
            throw new UserException($"{Path.GetFileName(path)} is part {At(SequenceOffset) + 1} of a database that is split over several files.", "Give the first file, and keep the others in the same folder.");
        // Firebird marks its files since 2.0, where InterBase went its own way.
        if ((raw & 0x8000) == 0 && major >= 11)
            throw new UserException($"{Path.GetFileName(path)} is an InterBase database (on-disk structure {major}), not a Firebird one.",
                "No Firebird can open it. Its data has to be copied with a program that connects to both.");
        if (major < 10)
            throw new UserException($"{Path.GetFileName(path)} is older than Firebird 1.0 (on-disk structure {major}).",
                "Back it up with its own gbak, and give the backup to FireUpdater.");
        if (major > 13)
            throw new UserException($"{Path.GetFileName(path)} was made by a Firebird newer than 5.0 (on-disk structure {major}).", "Look for a newer FireUpdater.");

        var flags = At(FlagsOffset);
        if ((flags & ActiveShadow) != 0)
            throw new UserException($"{Path.GetFileName(path)} is a shadow, a live copy that Firebird keeps of another file.", "Use the main database file.");
        if (major > 11 && (flags & (Encrypted | CryptInProgress)) != 0)
            throw new UserException($"{Path.GetFileName(path)} is encrypted.", $"Its own server has the key. {ThroughServer} Or decrypt it there first: ALTER DATABASE DECRYPT.");
        if ((flags & BackupMask) != 0)
            throw new UserException($"{Path.GetFileName(path)} is locked for an nbackup copy, so recent changes are in a separate .delta file.",
                $"Its own server reads both. {ThroughServer} Or unlock it there first: nbackup -N DATABASE.");
        var next = NextFile(page, major);
        if (next is not null && major == 10)
            throw new UserException($"{Path.GetFileName(path)} is split over several files.", "Back it up with its own gbak, and give the backup to FireUpdater.");

        return new HeaderPage(major, At(major <= 11 ? 62 : 64), pageSize,
            (flags & (major <= 11 ? 0x100 : 0x10)) != 0 ? 3 : 1, (flags & ReadOnlyFlag(major)) != 0) { Files = next is null ? [] : FindFiles(path, next, major) };
    }

    /// <summary>The files a database or a backup consists of. Nearly always one.</summary>
    public static string[] FilesOf(string path) => BackupFile.Read(path) is null && Read(path).Files is { Count: > 0 } files ? [.. files.Select(file => file.Path)] : [path];

    /// <summary>All files of a database that is split over several, in order and with the first; otherwise empty.</summary>
    public IReadOnlyList<PartFile> Files { get; init; } = [];

    /// <param name="LastPage">The number of its last page in the whole database, or null for the last file.</param>
    public sealed record PartFile(string Path, uint? LastPage);

    private const int SequenceOffset = 40, EndOffset = 66;

    private static List<PartFile> FindFiles(string first, PartFile next, int major)
    {
        var files = new List<PartFile> { new(first, next.LastPage) };
        for (var following = next; following is not null;)
        {
            var name = $"part {files.Count + 1} of {Path.GetFileName(first)}";
            // Beside the first file before where the header says: that can still be the original of a copy.
            var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(first))!, Path.GetFileName(following.Path));
            if (!File.Exists(path)) path = following.Path;
            if (!File.Exists(path)) throw new UserException($"{following.Path}, {name}, is not there.", $"This database is split over several files. Put all of them in the folder of {Path.GetFileName(first)}.");
            var page = new byte[1024];
            using (var file = OpenShared(path))
                if (file.ReadAtLeast(page, page.Length, throwOnEndOfStream: false) < page.Length || page[0] != 1 || BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(SequenceOffset)) != files.Count)
                    throw new UserException($"{path} is not {name}.", "A file of another database has its name. Put the right one in its place.");
            following = NextFile(page, major);
            files.Add(new PartFile(path, following?.LastPage));
        }
        return files;
    }

    /// <summary>
    /// Marks a working copy read-only, so that no engine can write to it, or to a shadow file it names, and takes it
    /// out of shutdown so that it can be opened.
    /// </summary>
    public static void MakeCopyReadOnly(string copy, int odsMajor)
    {
        using var file = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var bytes = new byte[2];
        file.Position = FlagsOffset;
        file.ReadExactly(bytes);
        var flags = (BinaryPrimitives.ReadUInt16LittleEndian(bytes) | ReadOnlyFlag(odsMajor)) & ~ShutdownMask;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)flags);
        file.Position = FlagsOffset;
        file.Write(bytes);
    }

    /// <summary>Undoes <see cref="MakeCopyReadOnly"/> on a working copy.</summary>
    public static void MakeCopyWritable(string copy, int odsMajor)
    {
        using var file = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var bytes = new byte[2];
        file.Position = FlagsOffset;
        file.ReadExactly(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(bytes) & ~ReadOnlyFlag(odsMajor)));
        file.Position = FlagsOffset;
        file.Write(bytes);
    }

    /// <summary>Opens for reading and refuses when any program has the file open for writing.</summary>
    public static FileStream OpenShared(string path)
    {
        if (!File.Exists(path)) throw new UserException($"There is no file {path}.");
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        }
        catch (UnauthorizedAccessException)
        {
            throw new UserException($"There is no permission to read {path}.", "Start the terminal as administrator, or copy the file to a folder of your own.");
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            throw new UserException($"{path} is in use, probably by a Firebird server. A copy made now could be damaged.",
                "Close the programs that use it, or upgrade it through the server: fireupdater upgrade localhost:PATH --to VERSION.");
        }
    }

    /// <summary>Entries of type, length and data follow the fixed part of the header.</summary>
    private static IEnumerable<(int Type, Range Data)> Entries(byte[] page, int major)
    {
        for (var at = major switch { 10 or 11 => 96, 12 => 132, _ => 128 }; at + 1 < page.Length && page[at] != 0 && at + 2 + page[at + 1] <= page.Length; at += page[at + 1] + 2)
            yield return (page[at], (at + 2)..(at + 2 + page[at + 1]));
    }

    /// <summary>The types of the entries with the name of the next file and the last page of this one.</summary>
    private static (int NextFile, int LastPage) EntryTypes(int major) => major <= 11 ? (3, 4) : (2, 3);

    /// <summary>The next file of a split database, with the last page of this one, or null.</summary>
    private static PartFile? NextFile(byte[] page, int major)
    {
        var types = EntryTypes(major);
        var (name, last) = ((string?)null, 0u);
        foreach (var (type, data) in Entries(page, major))
        {
            if (type == types.NextFile) name = Firebird.TextRepair.Lenient(page[data]);
            if (type == types.LastPage && page[data] is { Length: 4 } number) last = BinaryPrimitives.ReadUInt32LittleEndian(number);
        }
        return name is null ? null : new PartFile(name, last);
    }

    /// <summary>
    /// Writes a split database into one file. Every file but the first starts with a header of its own, which is left out,
    /// and the header of the first no longer names another.
    /// </summary>
    public async Task Join(Stream to, CancellationToken cancel)
    {
        long pages = 0;
        var buffer = new byte[1 << 20];
        for (var i = 0; i < Files.Count; i++)
        {
            await using var from = OpenShared(Files[i].Path);
            if (i > 0) from.Position = PageSize;
            // A file can be longer than what is used of it.
            var left = Files[i].LastPage is { } last ? (last + 1 - pages) * PageSize : long.MaxValue;
            var written = 0L;
            for (int read; left > 0 && (read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), cancel)) > 0; left -= read, written += read)
                await to.WriteAsync(buffer.AsMemory(0, read), cancel);
            pages += written / PageSize;
            if (left == 0 || Files[i].LastPage is null) continue;
            // This file is not full yet, so nothing is in the next ones but the two pages they were created with.
            if (Files.Skip(i + 1).Any(file => new FileInfo(file.Path).Length > 2 * PageSize))
                throw new UserException($"{Files[i].Path} is shorter than the database says.", Firebird.FirebirdException.DamageAdvice);
            break;
        }

        var page = new byte[1024];
        to.Position = 0;
        await to.ReadExactlyAsync(page, cancel);
        var types = EntryTypes(OdsMajor);
        var entries = Entries(page, OdsMajor).ToList();
        var (start, end) = (entries[0].Data.Start.Value - 2, entries[^1].Data.End.Value);
        var kept = entries.Where(entry => entry.Type != types.NextFile && entry.Type != types.LastPage).SelectMany(entry => page[(entry.Data.Start.Value - 2)..entry.Data.End.Value]).ToArray();
        page.AsSpan(start, end - start).Clear();
        kept.CopyTo(page, start);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(EndOffset), (ushort)(start + kept.Length));
        to.Position = 0;
        await to.WriteAsync(page, cancel);
    }

    private static UserException NotADatabase(string path) =>
        new($"{Path.GetFileName(path)} is not a Firebird database.", "It is not a backup made by gbak either.");
}
