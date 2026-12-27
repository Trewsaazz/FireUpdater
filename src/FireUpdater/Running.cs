using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FireUpdater;

/// <summary>What Windows has to know about long work, and about the programs that do it.</summary>
internal static partial class Running
{
    /// <summary>Quiet work, such as an index over a very large table, still uses the processor or the disk.</summary>
    private static readonly TimeSpan Unusual = TimeSpan.FromMinutes(5);

    public const string NoSign = "no sign of work for ";

    /// <summary>
    /// Ends a program together with this one, even when this one is killed: gbak would otherwise go on writing to a file
    /// that nobody waits for. Reports when it has done nothing at all for a while.
    /// </summary>
    /// <returns>Ends the watch. The program itself goes on.</returns>
    public static IDisposable Watch(Process process, Action<string>? report, TimeSpan? unusual = null)
    {
        // Without this the program still works, so a Windows that refuses is no reason to stop.
        try { AssignProcessToJobObject(Job, process.Handle); }
        catch (InvalidOperationException) { } // already ended
        var limit = unusual ?? Unusual;
        var (last, since) = (0L, Stopwatch.StartNew());
        return new Timer(_ =>
        {
            if (Work(process) is not { } work) return;
            if (work != last) (last, since) = (work, Stopwatch.StartNew());
            else if (since.Elapsed >= limit) report?.Invoke($"{NoSign}{Words.Duration(since.Elapsed)}. Ctrl+C stops it, and the original stays as it is");
        }, null, limit / 10, limit / 10);
    }

    /// <summary>A number that grows with everything a process does, or null when it has ended.</summary>
    private static long? Work(Process process)
    {
        try { return GetProcessIoCounters(process.Handle, out var io) ? process.TotalProcessorTime.Ticks + io.Reads + io.Writes + io.Others : null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>
    /// A Firebird program that crashes would open a window and wait for a click, and at night nobody is there. The programs
    /// started from here take this over.
    /// </summary>
    public static void WithoutErrorWindows() => SetErrorMode(0x8003);

    [LibraryImport("kernel32")]
    private static partial uint SetErrorMode(uint mode);

    /// <summary>Keeps the computer from going to sleep by itself until this is disposed.</summary>
    public static IDisposable KeepAwake()
    {
        var reason = Marshal.StringToHGlobalUni("FireUpdater is working on a database");
        try
        {
            var request = PowerCreateRequest(new Reason { Flags = SimpleReason, Text = reason });
            PowerSetRequest(request, SystemRequired);
            return request; // closing it ends the request
        }
        finally { Marshal.FreeHGlobal(reason); }
    }

    private static readonly SafeFileHandle Job = CreateJob();

    private static SafeFileHandle CreateJob()
    {
        var job = CreateJobObject(0, 0);
        var limits = new JobLimits { LimitFlags = KillOnJobClose };
        SetInformationJobObject(job, ExtendedLimits, limits, Marshal.SizeOf<JobLimits>());
        return job;
    }

    private const int ExtendedLimits = 9, KillOnJobClose = 0x2000, SimpleReason = 1, SystemRequired = 1;

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION; only the flags are used.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct JobLimits
    {
        [FieldOffset(16)] public int LimitFlags;
    }

    /// <summary>REASON_CONTEXT, with room for its longer form.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct Reason
    {
        [FieldOffset(4)] public int Flags;
        [FieldOffset(8)] public nint Text;
    }

    [StructLayout(LayoutKind.Explicit, Size = 48)]
    private struct IoCounters
    {
        [FieldOffset(0)] public long Reads;
        [FieldOffset(8)] public long Writes;
        [FieldOffset(16)] public long Others;
    }

    [LibraryImport("kernel32", EntryPoint = "CreateJobObjectW")]
    private static partial SafeFileHandle CreateJobObject(nint security, nint name);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int kind, in JobLimits limits, int size);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(nint process, out IoCounters counters);

    [LibraryImport("kernel32")]
    private static partial SafeFileHandle PowerCreateRequest(in Reason reason);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(SafeFileHandle request, int kind);
}
