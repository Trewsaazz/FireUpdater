using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FireUpdater.Firebird;
using FireUpdater.Reporting;
using FireUpdater.Verify;

namespace FireUpdater.Workers;

/// <summary>
/// Work that needs a Firebird engine runs in a copy of this program, one engine per process: two client libraries in
/// one process fight over configuration, ICU and lock files.
/// </summary>
internal static class WorkerProcess
{
    public const string Argument = "__worker";

    /// <summary>Runs a task in a new process and returns its result.</summary>
    public static async Task<T> Run<T>(WorkerRequest request, string scratch, Action<string, long>? progress, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "fireupdater.exe"), Argument)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false), CreateNoWindow = true,
        };
        FirebirdEnvironment.Apply(start, new Engine(request.Engine).Folder, scratch);
        using var process = Start(start);
        using var registration = cancel.Register(() => Stop(process));
        using var watch = Running.Watch(process, text => progress?.Invoke(text, 0));
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
            process.StandardInput.Close();
        }
        catch (IOException) { } // it died before reading; the exit below says why

        T? result = default;
        var done = false;
        WorkerMessage? failure = null;
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            if (Read(line) is not { } message) continue;
            if (message.Error is not null) failure = message;
            else if (message.Result is { } element) { result = element.Deserialize<T>(); done = true; }
            else progress?.Invoke(message.Step ?? "", message.Rows);
        }
        await process.WaitForExitAsync(CancellationToken.None);
        cancel.ThrowIfCancellationRequested();
        if (failure is { Advice: not null }) throw new UserException(failure.Error!, failure.Advice);
        if (failure is not null)
        {
            if (FirebirdException.Unanswered(failure.Error!) is { } unanswered) throw unanswered;
            var error = new FirebirdException(failure.Error!, failure.Code);
            if (FirebirdException.IsForbidden(error.Message)) throw new UserException($"This login has too few rights: {error.Message}", FirebirdException.RightsAdvice);
            throw error.IsDamage ? new UserException($"The database file is damaged: {error.Message}", FirebirdException.DamageAdvice) : error;
        }
        if (done) return result!;
        var stopped = Stopped(request.Engine, process.ExitCode);
        // Only .NET ends with this code, so the mistake is in this program. With any other, Firebird's own code crashed or something ended it.
        throw process.ExitCode == unchecked((int)0xE0434352) ? new UserException(stopped.Message, ErrorLog.Write($"{request.Task}\n{await errors}")) : stopped;
    }

    public static UserException Stopped(string engine, int exitCode) => new($"The Firebird {engine} engine stopped unexpectedly (exit code {exitCode}).",
        $"Something may have ended it, or the memory ran out: run this again. If it stops at the same place, the file is probably damaged. {FirebirdException.DamageAdvice}");
    /// <summary>Null for a line that a crash cut off, or that Firebird's own code printed. Without a result, the run fails anyway.</summary>
    internal static WorkerMessage? Read(string line)
    {
        try { return JsonSerializer.Deserialize<WorkerMessage>(line); }
        catch (JsonException) { return null; }
    }

    private static Process Start(ProcessStartInfo start)
    {
        try { return Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception error) { throw Tool.CannotStart("fireupdater.exe", error); }
    }

    internal static void Stop(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { } // already gone
    }

    /// <summary>The other side: runs inside the worker process.</summary>
    public static void Serve()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        void Send(WorkerMessage message) { lock (output) output.WriteLine(JsonSerializer.Serialize(message)); }
        try
        {
            var request = JsonSerializer.Deserialize<WorkerRequest>(Console.In.ReadLine()!)!;
            Isc.Load(new Engine(request.Engine).Folder);
            var result = WorkerTasks.Run(request, (step, rows) => Send(new WorkerMessage(step, rows)));
            Send(new WorkerMessage(Result: JsonSerializer.SerializeToElement(result)));
        }
        catch (Exception caught) when (Cause(caught) is UserException error)
        {
            Send(new WorkerMessage(Error: error.Message, Advice: error.Advice ?? ""));
        }
        catch (Exception caught) when (Cause(caught) is FirebirdException error)
        {
            Send(new WorkerMessage(Error: error.Message, Code: error.Code));
        }
        // Every connection is closed by now, and the result is on its way: an engine that hangs here has nothing left to say.
        Task.Run(Isc.Unload).Wait(2000);
        Process.GetCurrentProcess().Kill();
    }

    /// <summary>Work on several connections at once wraps the error of one of them.</summary>
    private static Exception? Cause(Exception error) => error is AggregateException ? error.InnerException : error;
}

internal static class FirebirdEnvironment
{
    /// <summary>Points a process at one engine and one folder for sort files, whatever Firebird this machine has set up.</summary>
    /// <remarks>
    /// The lock folder stays Firebird's standard one. Its files are shared memory whose names count for the whole
    /// machine, so an engine with a folder of its own fails while any other Firebird program is running.
    /// </remarks>
    public static void Apply(ProcessStartInfo start, string engineFolder, string scratch)
    {
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("ISC_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("FIREBIRD", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        start.Environment["FIREBIRD"] = engineFolder;
        start.Environment["FIREBIRD_TMP"] = scratch;
    }
}
