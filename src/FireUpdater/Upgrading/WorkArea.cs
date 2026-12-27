using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace FireUpdater.Upgrading;

/// <summary>A private folder for temporary files, removed at the end whatever happens.</summary>
internal sealed partial class WorkArea : IDisposable
{
    /// <param name="forFirebird">False for a folder in which no Firebird program works.</param>
    public WorkArea(string parent, bool forFirebird = true)
    {
        if (!Directory.Exists(parent)) throw new UserException($"There is no folder {parent}.", "Create it first, or choose another one with --work.");
        if (forFirebird && !IsUsable(parent))
            throw new UserException($"Firebird cannot work in {parent}.", "Use --work with a folder on a disk of this computer, with a short name and plain letters.");
        var folder = new DirectoryInfo(Path.Combine(parent, $"fireupdater-{Guid.NewGuid():N}"[..20]));
        try
        {
            if (parent == Shared) folder.Create(OnlyThisUser());
            else folder.Create();
            Folder = folder.FullName;
            _inUse = new FileStream(File(InUse), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (UnauthorizedAccessException) { throw new UserException($"There is no permission to write in {parent}.", "Choose another folder with --out or --work."); }
    }

    /// <summary>The folder of a run that was killed.</summary>
    private WorkArea(string folder, FileStream inUse) => (Folder, _inUse) = (folder, inUse);

    public string Folder { get; }

    /// <summary>Held open for as long as the run lives. Windows lets go of it when the program is killed or the power fails.</summary>
    private readonly FileStream _inUse;

    private const string InUse = "in-use";

    [GeneratedRegex(@"^fireupdater-[0-9a-f]{8}$")]
    private static partial Regex Name();

    /// <summary>Removes the folders of runs that were killed: each holds a copy of a database. Returns their size.</summary>
    /// <param name="isWanted">Whether the run can go on from what is in the folder. The first such one is kept.</param>
    public static long RemoveLeftovers(string parent, Func<WorkArea, bool> isWanted, out WorkArea? wanted)
    {
        var freed = 0L;
        wanted = null;
        if (!Directory.Exists(parent)) return 0;
        foreach (var folder in new DirectoryInfo(parent).EnumerateDirectories("fireupdater-*").Where(folder => Name().IsMatch(folder.Name)))
        {
            try
            {
                // Without the file it is not ours, or another run is just starting or ending.
                var inUse = new FileStream(Path.Combine(folder.FullName, InUse), FileMode.Open, FileAccess.Write, FileShare.None);
                try
                {
                    var left = new WorkArea(folder.FullName, inUse);
                    if (wanted is null && isWanted(left))
                    {
                        wanted = left;
                        continue;
                    }
                }
                finally { if (wanted?._inUse != inUse) inUse.Dispose(); }
                var size = folder.EnumerateFiles().Sum(file => file.Length);
                folder.Delete(recursive: true);
                freed += size;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // in use, or of another user
        }
        return freed;
    }

    /// <summary>Firebird keeps paths in 255 bytes, and the names of the files in the folder have to fit too.</summary>
    private const int LongestFolder = 200;

    /// <summary>Firebird takes a network path for the name of a server and tries to sign in there.</summary>
    public static bool IsUsable(string folder) => folder.Length <= LongestFolder && AnsiPath.TryEncode(folder) is not null && !folder.StartsWith(@"\\", StringComparison.Ordinal)
        && !(Path.GetPathRoot(folder) is { Length: 3 } root && new DriveInfo(root).DriveType == DriveType.Network);

    /// <summary>The user's temporary folder, or the one all users share when their name has letters Firebird cannot use.</summary>
    public static string Temp => IsUsable(Path.GetTempPath()) ? Path.GetTempPath() : Shared;

    private static readonly string Shared = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    /// <summary>Other users of the computer can read what is in the shared folder, unless told otherwise.</summary>
    private static DirectorySecurity OnlyThisUser()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    [LibraryImport("kernel32", EntryPoint = "GetVolumePathNameW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathName(string path, [Out] char[] volume, uint size);

    [LibraryImport("kernel32", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string folder, out ulong available, nint total, nint free);

    /// <summary>The disk, network share or mounted folder a path is on.</summary>
    private static string Volume(string path)
    {
        var volume = new char[Math.Max(260, path.Length + 2)];
        return GetVolumePathName(path, volume, (uint)volume.Length) ? new string(volume, 0, Array.IndexOf(volume, '\0')) : Path.GetPathRoot(path)!;
    }

    public bool IsOnSameDisk(string folder) => string.Equals(Volume(Folder), Volume(folder), StringComparison.OrdinalIgnoreCase);

    public string File(string name) => Path.Combine(Folder, name);

    /// <summary>Stops before anything is written when the disk cannot hold the temporary files and the result.</summary>
    public void RequireSpace(long bytes) => RequireSpace(Folder, bytes, "--work");

    /// <param name="option">Chooses another disk.</param>
    public static void RequireSpace(string folder, long bytes, string option)
    {
        // Asks for the folder, not the disk: it may be a network share, or have a quota.
        if (GetDiskFreeSpaceEx(folder, out var free, 0, 0) && free < (ulong)bytes)
            throw new UserException($"Not enough free space on {Volume(folder)}: this needs about {Words.Size(bytes)}, and {Words.Size((long)free)} is free.",
                $"Free some space, or use {option} with a folder on another disk.");
    }

    /// <summary>
    /// Gives a finished file its final name. That name must never belong to half a file, also when the power fails, so a
    /// file from elsewhere is copied there under a temporary name and compared first. From the same disk it could be moved,
    /// but it would keep the permissions of the folder it came from.
    /// </summary>
    public async Task Publish(string file, string final, CancellationToken cancel)
    {
        if (string.Equals(Path.GetDirectoryName(Folder), Path.GetDirectoryName(final), StringComparison.OrdinalIgnoreCase))
        {
            using (var written = new FileStream(file, FileMode.Open, FileAccess.ReadWrite)) written.Flush(flushToDisk: true);
            System.IO.File.Move(file, final);
            return;
        }
        // Room for the copy.
        foreach (var other in Directory.EnumerateFiles(Folder).Where(other => !string.Equals(other, file, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(other) is not (InUse or SavePoint.Name))) System.IO.File.Delete(other);
        using var beside = new WorkArea(Path.GetDirectoryName(final)!, forFirebird: false);
        var copy = beside.File("result");
        await using (var from = System.IO.File.OpenRead(file))
        await using (var to = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
        {
            await from.CopyToAsync(to, 4 << 20, cancel);
            to.Flush(flushToDisk: true);
        }
        if (await Hash(file) != await Hash(copy)) throw new UserException($"The copy in {Path.GetDirectoryName(final)} is not the same as the file it was made from.", "The disk or the network may be damaged. Choose another folder with --out.");
        System.IO.File.Move(copy, final);

        async Task<string> Hash(string path)
        {
            await using var stream = System.IO.File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancel));
        }
    }

    /// <summary>Copies a database in, marked read-only so that no engine writes to it. The original is only read.</summary>
    /// <param name="header">Null for a file that is not a database.</param>
    public async Task Copy(string file, string name, HeaderPage? header, CancellationToken cancel)
    {
        var copy = File(name);
        await using (var from = HeaderPage.OpenShared(file))
        await using (var to = new FileStream(copy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            if (header is { Files.Count: > 0 }) await header.Join(to, cancel);
            else await from.CopyToAsync(to, 4 << 20, cancel);
        if (header is not null) HeaderPage.MakeCopyReadOnly(copy, header.OdsMajor);
    }

    /// <summary>Set when Windows shuts down in the middle of a run: the next one goes on from what is there.</summary>
    public static volatile bool KeepsProgress;

    public void Dispose()
    {
        _inUse.Dispose();
        if (KeepsProgress && SavePoint.IsIn(this)) return;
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

    public static string Duration(TimeSpan time) => time switch
    {
        { TotalSeconds: < 90 } => $"{Math.Max(1, (int)time.TotalSeconds)} s",
        { TotalMinutes: < 90 } => $"{(int)Math.Round(time.TotalMinutes)} min",
        _ => $"{(int)time.TotalHours} h {time.Minutes} min",
    };

    public static string Count(long number, string one, string? many = null) => $"{number:N0} {(number == 1 ? one : many ?? one + "s")}";
}
