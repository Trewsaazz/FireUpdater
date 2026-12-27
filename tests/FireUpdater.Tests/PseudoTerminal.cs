using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FireUpdater.Tests;

/// <summary>Runs the program in a real console without a window, reads what it shows and presses keys.</summary>
internal sealed partial class PseudoTerminal : IDisposable
{
    public const string Down = "\u001b[B", Enter = "\r", CtrlC = "\u0003";

    private readonly IntPtr _console;
    private readonly FileStream _keys;
    private readonly SafeWaitHandle _process;
    private readonly StringBuilder _output = new();
    private int _seen;

    /// <summary>The program inherits this, and on a build server Spectre.Console asks nobody anything.</summary>
    static PseudoTerminal() => Environment.SetEnvironmentVariable("GITHUB_ACTIONS", null);

    public PseudoTerminal(string folder, string[] arguments, int columns = 120)
    {
        Check(CreatePipe(out var keysRead, out var keysWrite, 0, 0));
        Check(CreatePipe(out var outputRead, out var outputWrite, 0, 0));
        Marshal.ThrowExceptionForHR(CreatePseudoConsole(columns | 60 << 16, keysRead, outputWrite, 0, out _console));
        keysRead.Dispose();
        outputWrite.Dispose();
        _keys = new FileStream(keysWrite, FileAccess.Write, 1);

        SetConsoleCtrlHandler(0, false); // a runner that was told to ignore Ctrl+C would pass that on to the program

        nint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
        Check(UpdateProcThreadAttribute(attributes, 0, 0x20016, _console, IntPtr.Size, 0, 0));
        // Without the flag for its own handles, which stay empty, the program would write to those of the test runner.
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = 0x100, Attributes = attributes };
        var command = string.Join(' ', arguments.Prepend(Path.Combine(AppContext.BaseDirectory, "fireupdater.exe")).Select(argument => $"\"{argument}\""));
        Check(CreateProcess(null, new StringBuilder(command), 0, 0, false, 0x80000, 0, folder, ref startup, out var process));
        DeleteProcThreadAttributeList(attributes);
        Marshal.FreeHGlobal(attributes);
        CloseHandle(process.Thread);
        _process = new SafeWaitHandle(process.Process, true);

        var reader = new StreamReader(new FileStream(outputRead, FileAccess.Read, 1), Encoding.UTF8);
        new Thread(() =>
        {
            var buffer = new char[4096];
            try
            {
                while (reader.Read(buffer) is > 0 and var count)
                    lock (_output) _output.Append(buffer, 0, count);
            }
            catch (IOException) { } // the console is closed
        }) { IsBackground = true }.Start();
    }

    /// <summary>All that was shown, without colours and without spaces: the console moves over spaces and wraps lines where it likes.</summary>
    public string Shown
    {
        get { lock (_output) return Squeeze(_output.ToString()); }
    }

    private static string Squeeze(string text) => Spaces().Replace(Sequences().Replace(text, ""), "");

    /// <summary>Waits until the text is shown, after what was waited for before, and then presses the keys.</summary>
    public async Task Answer(string text, string keys)
    {
        await See(text);
        Press(keys);
    }

    /// <remarks>Tests that end engines by force can make every other engine on the computer wait ten seconds, a few times.</remarks>
    public async Task See(string text)
    {
        var wanted = Squeeze(text);
        for (var end = DateTime.UtcNow.AddSeconds(120); ; await Task.Delay(30, TestFolder.Cancel))
        {
            var shown = Shown;
            var at = shown.IndexOf(wanted, _seen, StringComparison.Ordinal);
            if (at >= 0) { _seen = at + wanted.Length; return; }
            if (DateTime.UtcNow > end || HasEnded(0)) Assert.Fail($"\"{text}\" was not shown after: {shown[Math.Max(0, _seen - 200)..]}");
        }
    }

    public void Press(string keys)
    {
        _keys.Write(Encoding.UTF8.GetBytes(keys));
        _keys.Flush();
    }

    /// <summary>Presses a key at the last question, since the window would close with the program, and gives the exit code.</summary>
    public async Task<int> Close()
    {
        await Answer("Press any key to close.", " ");
        return await Exit();
    }

    public async Task<int> Exit()
    {
        for (var end = DateTime.UtcNow.AddSeconds(120); !HasEnded(0); await Task.Delay(30, TestFolder.Cancel))
            if (DateTime.UtcNow > end) Assert.Fail($"The program does not end: {Shown}");
        Check(GetExitCodeProcess(_process, out var code));
        return code;
    }

    private bool HasEnded(int wait) => WaitForSingleObject(_process, wait) == 0;

    public void Dispose()
    {
        if (!HasEnded(0)) TerminateProcess(_process, 1);
        HasEnded(5000);
        ClosePseudoConsole(_console);
        _keys.Dispose();
        _process.Dispose();
    }

    private static void Check(bool success)
    {
        if (!success) throw new Win32Exception();
    }

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(\x07|\x1b\\)|\x1b[^\[\]]")]
    private static partial Regex Sequences();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved3, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint attributes, int size);
    [DllImport("kernel32")]
    private static extern int CreatePseudoConsole(int size, SafeFileHandle input, SafeFileHandle output, int flags, out IntPtr console);
    [DllImport("kernel32")]
    private static extern void ClosePseudoConsole(IntPtr console);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint attribute, nint value, nint size, nint previous, nint returned);
    [DllImport("kernel32")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
    private static extern bool CreateProcess(string? program, StringBuilder command, nint process, nint thread, bool inherit, int flags, nint environment, string folder, ref StartupInfo startup, out ProcessInformation information);
    [DllImport("kernel32")]
    private static extern bool SetConsoleCtrlHandler(nint handler, bool add);
    [DllImport("kernel32")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32")]
    private static extern int WaitForSingleObject(SafeWaitHandle handle, int milliseconds);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int code);
    [DllImport("kernel32")]
    private static extern bool TerminateProcess(SafeWaitHandle process, int code);
}
