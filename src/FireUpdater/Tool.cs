using System.Diagnostics;
using System.Text;

namespace FireUpdater;

/// <summary>Runs one of Firebird's own programs.</summary>
internal static class Tool
{
    public sealed record Result(int ExitCode, List<string> Output)
    {
        /// <summary>The lines that say something went wrong, without the progress lines around them.</summary>
        public List<string> Problems => Output.Where(line => line.Contains("ERROR", StringComparison.Ordinal) || line.Contains("WARNING", StringComparison.Ordinal) || !line.StartsWith("gbak:", StringComparison.Ordinal))
            .Where(line => line.Trim().Length > 0).Distinct().ToList();
    }

    /// <summary>
    /// Runs in <paramref name="folder"/>, so that file names can be short and plain. The login goes through the
    /// environment, because a command line is visible to every program on the machine.
    /// </summary>
    /// <param name="beforeRetry">Clears what a run left behind that ended because the file was held for a moment.</param>
    public static async Task<Result> Run(Engine engine, string tool, IReadOnlyList<string> arguments, string folder, string? user, string? password, Action<string>? onLine, CancellationToken cancel, Action? beforeRetry = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await RunOnce(engine, tool, arguments, folder, user, password, onLine, cancel);
            if (result.ExitCode == 0 || attempt == FirebirdException.BusyRetries || !result.Output.Any(FirebirdException.IsBusyFile)) return result;
            await Task.Delay(FirebirdException.BusyPause, cancel);
            beforeRetry?.Invoke();
        }
    }

    private static Process Start(ProcessStartInfo start, Engine engine, string tool)
    {
        try { return Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new UserException($"{tool}.exe of {engine} cannot be started: {error.Message}", "A virus scanner may have removed it. Unpack FireUpdater again, and make an exception for its folder.");
        }
    }

    private static async Task<Result> RunOnce(Engine engine, string tool, IReadOnlyList<string> arguments, string folder, string? user, string? password, Action<string>? onLine, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(Path.Combine(engine.Folder, tool + ".exe"), arguments)
        {
            WorkingDirectory = folder, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.Latin1, StandardErrorEncoding = Encoding.Latin1, // bytes, decoded per line below
        };
        FirebirdEnvironment.Apply(start, engine.Folder, folder);
        start.Environment["ISC_USER"] = string.IsNullOrEmpty(user) ? "SYSDBA" : user;
        if (!string.IsNullOrEmpty(password)) start.Environment["ISC_PASSWORD"] = password;

        using var process = Start(start, engine, tool);
        using var registration = cancel.Register(() => WorkerProcess.Stop(process));
        process.StandardInput.Close();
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
        await Task.WhenAll(Read(process.StandardOutput), Read(process.StandardError));
        await process.WaitForExitAsync(CancellationToken.None);
        cancel.ThrowIfCancellationRequested();
        return new Result(process.ExitCode, output);
    }
}
