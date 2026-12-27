using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FireUpdater;

/// <summary>Runs one of Firebird's own programs.</summary>
internal static partial class Tool
{
    public sealed record Result(int ExitCode, List<string> Output)
    {
        /// <summary>The lines that say something went wrong, without the progress lines around them.</summary>
        public List<string> Problems => Said is [] && ExitCode != 0 ? ["It stopped halfway: a file is not complete, or the disk is full."] : Said;

        private List<string> Said => Output.Where(line => line.Contains("ERROR", StringComparison.Ordinal) || line.Contains("WARNING", StringComparison.Ordinal) || !line.StartsWith("gbak:", StringComparison.Ordinal))
            .Where(line => line.Trim().Length > 0).Distinct().ToList();
    }

    /// <param name="OnLine">Gets every line it prints.</param>
    public sealed record Command(Engine Engine, string Tool, IReadOnlyList<string> Arguments, string? User, string? Password, Action<string>? OnLine);

    /// <summary>
    /// Runs in <paramref name="folder"/>, so that file names can be short and plain. The login goes through the
    /// environment, because a command line is visible to every program on the machine.
    /// </summary>
    /// <param name="beforeRetry">Clears what a run left behind that ended because the file was held for a moment.</param>
    public static async Task<Result> Run(Engine engine, string tool, IReadOnlyList<string> arguments, string folder, string? user, string? password, Action<string>? onLine, CancellationToken cancel, Action? beforeRetry = null)
    {
        var command = new Command(engine, tool, arguments, user, password, onLine);
        return await Retry(async () =>
        {
            using var process = Start(command, folder);
            return await Finish(process, onLine, readsOutput: true, cancel);
        }, result => result, beforeRetry, cancel);
    }

    /// <summary>Runs two programs at once, where the second reads what the first writes, so that no file is needed between them.</summary>
    /// <param name="pass">Brings everything from the first to the second.</param>
    /// <returns>The first result is null when the second ended before it: with everything, or with a reason of its own.</returns>
    public static Task<(Result? First, Result Second)> RunJoined(Command first, Command second, string folder, Func<Stream, Stream, Task> pass, CancellationToken cancel, Action? beforeRetry = null) =>
        Retry<(Result? First, Result Second)>(async () =>
        {
            using var writer = Start(first, folder);
            Process? reader = null;
            try
            {
                reader = Start(second, folder, readsInput: true);
                var (writing, reading) = (Finish(writer, first.OnLine, readsOutput: false, cancel), Finish(reader, second.OnLine, readsOutput: true, cancel));
                var passing = pass(writer.StandardOutput.BaseStream, reader.StandardInput.BaseStream);
                // The second knows by itself when it has everything, and the gbak of 2.5 takes three seconds to end. Ending it
                // leaves an empty file, fb_trace_ and six letters, in the folder that all Firebird programs share.
                if (await Task.WhenAny(passing, reading) == reading || passing.IsFaulted)
                {
                    // Since 3.0 an engine has to take itself off a list that all Firebird programs share, or they wait for it later.
                    if (string.CompareOrdinal(first.Engine.Version, "3.0") >= 0)
                    {
                        if (passing.IsCompleted) writer.StandardOutput.Close(); // else it waits for somebody to read on
                        await Task.WhenAny(writing, Task.Delay(TimeSpan.FromSeconds(5), cancel));
                    }
                    WorkerProcess.Stop(writer);
                    try { await passing; }
                    catch (IOException) { } // nobody reads any more
                    try { await writing; }
                    catch (OperationCanceledException) { } // the second says the same
                    return (null, await reading);
                }
                await Task.WhenAny(writing);
                // The end of the input would look like the end of a disk, and it would ask for the next one.
                if (writing is { IsCompletedSuccessfully: true, Result.ExitCode: not 0 }) WorkerProcess.Stop(reader);
                else reader.StandardInput.Close();
                await Task.WhenAll(writing, reading);
                return (await writing, await reading);
            }
            catch
            {
                WorkerProcess.Stop(writer);
                if (reader is not null) WorkerProcess.Stop(reader);
                throw;
            }
            finally { reader?.Dispose(); }
        }, results => results.First is { ExitCode: not 0 } broken ? broken : results.Second, beforeRetry, cancel);

    private static async Task<T> Retry<T>(Func<Task<T>> run, Func<T, Result> judge, Action? beforeRetry, CancellationToken cancel)
    {
        for (var attempt = 0; ; attempt++)
        {
            var outcome = await run();
            var result = judge(outcome);
            if (result.ExitCode != 0 && result.Output.Select(FirebirdException.Unanswered).FirstOrDefault(error => error is not null) is { } unanswered) throw unanswered;
            if (result.ExitCode == 0 || attempt == FirebirdException.BusyRetries || !result.Output.Any(FirebirdException.IsBusyFile)) return outcome;
            await Task.Delay(FirebirdException.BusyPause, cancel);
            beforeRetry?.Invoke();
        }
    }

    private static Process Start(Command command, string folder, bool readsInput = false)
    {
        var start = new ProcessStartInfo(Path.Combine(command.Engine.Folder, command.Tool + ".exe"), command.Arguments)
        {
            WorkingDirectory = folder, CreateNoWindow = true, RedirectStandardInput = readsInput, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.Latin1, StandardErrorEncoding = Encoding.Latin1, // bytes, decoded per line below
        };
        FirebirdEnvironment.Apply(start, command.Engine.Folder, folder);
        start.Environment["ISC_USER"] = string.IsNullOrEmpty(command.User) ? "SYSDBA" : command.User;
        if (!string.IsNullOrEmpty(command.Password)) start.Environment["ISC_PASSWORD"] = command.Password;
        return Start(start, command.Engine, command.Tool);
    }

    private static Process Start(ProcessStartInfo start, Engine engine, string tool)
    {
        // When a backup ends too early or the disk is full, gbak asks for the next disk. It asks standard input if that is
        // a device, and otherwise a console that nobody sees, for ever. NUL is a device, and answers at once. A process
        // started here can only get this program's own input or a pipe, so NUL is that for a moment.
        lock (Nothing)
        {
            var own = GetStdHandle(StandardInput);
            SetStdHandle(StandardInput, Nothing.DangerousGetHandle());
            try { return Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception error) { throw CannotStart($"{tool}.exe of {engine}", error); }
            finally { SetStdHandle(StandardInput, own); }
        }
    }

    public static UserException CannotStart(string program, System.ComponentModel.Win32Exception error) =>
        new($"{program} cannot be started: {error.Message}", "A virus scanner may have removed or blocked it. Unpack FireUpdater again, and make an exception for its folder.");

    private static readonly SafeFileHandle Nothing = File.OpenHandle(@"\\.\NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Inheritable);

    private const int StandardInput = -10;

    [LibraryImport("kernel32")]
    private static partial nint GetStdHandle(int which);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int which, nint handle);

    /// <param name="readsOutput">False when what it prints is data for another program.</param>
    private static async Task<Result> Finish(Process process, Action<string>? onLine, bool readsOutput, CancellationToken cancel)
    {
        using var registration = cancel.Register(() => WorkerProcess.Stop(process));
        using var watch = Running.Watch(process, onLine);

        var output = new List<string>();
        async Task Read(StreamReader reader)
        {
            while (await reader.ReadLineAsync(CancellationToken.None) is { } raw)
            {
                var line = TextRepair.Lenient(Encoding.Latin1.GetBytes(raw)).TrimEnd();
                // Millions of rows give many progress lines; only what is not progress is worth keeping.
                if (!line.StartsWith("gbak:", StringComparison.Ordinal) || line.Contains("ERROR", StringComparison.Ordinal) || line.Contains("WARNING", StringComparison.Ordinal) || line.Contains("index", StringComparison.Ordinal))
                    lock (output) output.Add(line);
                onLine?.Invoke(line);
            }
        }
        await Task.WhenAll(readsOutput ? Read(process.StandardOutput) : Task.CompletedTask, Read(process.StandardError));
        await process.WaitForExitAsync(CancellationToken.None);
        cancel.ThrowIfCancellationRequested();
        return new Result(process.ExitCode, output);
    }
}
