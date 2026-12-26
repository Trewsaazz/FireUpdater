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
        // Firebird marks its files since 2.0, where InterBase went its own way.
        if ((raw & 0x8000) == 0 && major >= 11)
            throw new UserException($"{Path.GetFileName(path)} is an InterBase database (on-disk structure {major}), not a Firebird one.",
                "No Firebird can open it. Its data has to be copied with a program that connects to both.");
        if (major < 10)
            throw new UserException($"{Path.GetFileName(path)} is older than Firebird 1.0 (on-disk structure {major}).",
                "Back it up with its own gbak, and give the backup to FireUpdater.");
        if (major > 13)
            throw new UserException($"{Path.GetFileName(path)} was made by a Firebird newer than 5.0 (on-disk structure {major}).");

        var flags = At(FlagsOffset);
        if ((flags & ActiveShadow) != 0)
            throw new UserException($"{Path.GetFileName(path)} is a shadow, a live copy that Firebird keeps of another file.", "Use the main database file.");
        if (major > 11 && (flags & (Encrypted | CryptInProgress)) != 0)
            throw new UserException($"{Path.GetFileName(path)} is encrypted.", "Decrypt it on its own server first (ALTER DATABASE DECRYPT).");
        if ((flags & BackupMask) != 0)
            throw new UserException($"{Path.GetFileName(path)} is locked for an nbackup copy, so recent changes are in a separate .delta file.",
                "Unlock it on its own server first: nbackup -N <database>.");
        if (HasSecondFile(page, major, pageSize))
            throw new UserException($"{Path.GetFileName(path)} is split over several files.",
                major == 10 ? "Back it up with its own gbak, and give the backup to FireUpdater." : "Upgrade it through its server instead: fireupdater upgrade SERVER:PATH --to VERSION.");

        return new HeaderPage(major, At(major <= 11 ? 62 : 64), pageSize,
            (flags & (major <= 11 ? 0x100 : 0x10)) != 0 ? 3 : 1, (flags & ReadOnlyFlag(major)) != 0);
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
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            throw new UserException($"{path} is in use, probably by a Firebird server. A copy made now could be damaged.",
                "Close the programs that use it, or upgrade it through the server: fireupdater upgrade localhost:PATH --to VERSION.");
        }
    }

    private static bool HasSecondFile(byte[] page, int major, int pageSize)
    {
        // Entries of <type> <length> <data> follow the fixed part of the header.
        var secondFile = major <= 11 ? 3 : 2;
        for (var at = major switch { 10 or 11 => 96, 12 => 132, _ => 128 }; at + 1 < Math.Min(page.Length, pageSize) && page[at] != 0; at += page[at + 1] + 2)
            if (page[at] == secondFile) return true;
        return false;
    }

    private static UserException NotADatabase(string path) =>
        new($"{Path.GetFileName(path)} is not a Firebird database.", "It is not a backup made by gbak either.");
}
