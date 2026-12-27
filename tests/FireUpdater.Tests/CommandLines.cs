using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FireUpdater.Tests;

/// <summary>Collects the command lines of all programs that run meanwhile. Every user of the computer can see those.</summary>
internal sealed unsafe partial class CommandLines : IDisposable
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Thread _thread;
    private volatile bool _ends;

    public CommandLines()
    {
        _thread = new Thread(() =>
        {
            for (var last = false; !last; Thread.Sleep(10))
            {
                last = _ends;
                foreach (var name in new[] { "fireupdater", "gbak", "gfix", "isql" })
                    foreach (var process in Process.GetProcessesByName(name))
                        using (process)
                            if (Read(process.Id) is { } line) _seen.Add(line);
            }
        });
        _thread.Start();
    }

    public IReadOnlyCollection<string> End()
    {
        Dispose();
        return _seen;
    }

    public void Dispose()
    {
        _ends = true;
        _thread.Join();
    }

    private static string? Read(int id)
    {
        const uint queryLimitedInformation = 0x1000;
        const int commandLine = 60;
        var process = OpenProcess(queryLimitedInformation, false, id);
        if (process == 0) return null; // it has ended
        try
        {
            var buffer = new byte[1 << 16];
            fixed (byte* pointer = buffer)
            {
                if (NtQueryInformationProcess(process, commandLine, pointer, buffer.Length, out _) < 0) return null;
                // A length in bytes, and the address of the text, which is in the same buffer.
                return new string(*(char**)(pointer + 8), 0, *(ushort*)pointer / 2);
            }
        }
        finally { CloseHandle(process); }
    }

    [LibraryImport("kernel32")]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("ntdll")]
    private static partial int NtQueryInformationProcess(nint process, int kind, byte* buffer, int length, out int needed);
}
