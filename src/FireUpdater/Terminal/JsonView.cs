using System.Diagnostics;
using System.Text.Json;
using FireUpdater.Reporting;

namespace FireUpdater.Terminal;

/// <summary>For programs that start this one: one line of JSON for everything that happens.</summary>
internal sealed class JsonView : IProgressView
{
    public const string Option = "--json";
    private static readonly JsonSerializerOptions Line = new(Report.Json) { WriteIndented = false };
    private readonly Stopwatch _sinceUpdate = Stopwatch.StartNew();
    private readonly Lock _lock = new();
    private string _step = "";

    public void Begin(string step)
    {
        lock (_lock) _step = step;
        Write(new { step });
    }

    public void Detail(string text, double done = 0)
    {
        lock (_lock)
        {
            if (_sinceUpdate.ElapsedMilliseconds < 500) return;
            _sinceUpdate.Restart();
        }
        Write(new { step = _step, detail = text, done = Math.Round(done, 3) });
    }

    public void End(string summary) => Write(new { step = _step, summary });

    public static void Write(object message)
    {
        var line = JsonSerializer.Serialize(message, Line);
        lock (Line) Console.Out.WriteLine(line);
    }

    public static void Error(string message, string? advice, int code) => Write(new { error = message, advice, code });
}
