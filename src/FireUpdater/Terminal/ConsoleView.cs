using System.Diagnostics;
using Spectre.Console;

namespace FireUpdater.Terminal;

/// <summary>One line per step. In a terminal the line shows what is happening until the step ends.</summary>
internal sealed class ConsoleView(IAnsiConsole console) : IProgressView
{
    private const int Indent = 2, StepWidth = 14;
    private readonly bool _live = !Console.IsOutputRedirected && console.Profile.Capabilities.Ansi;
    private readonly Stopwatch _sinceUpdate = new();
    private readonly Lock _lock = new();
    private readonly Stopwatch _sinceBegin = new();
    private string? _step;

    public void Begin(string step)
    {
        lock (_lock)
        {
            _step = step;
            _sinceUpdate.Restart();
            _sinceBegin.Restart();
            if (_live) Rewrite("working");
        }
    }

    public void Detail(string text, double done = 0)
    {
        lock (_lock)
        {
            // Ten updates a second is all an eye can follow; more would slow the work down.
            if (!_live || _step is null || _sinceUpdate.ElapsedMilliseconds < 100) return;
            _sinceUpdate.Restart();
            Rewrite(done > 0 ? $"{done:P0}{Left(_sinceBegin.Elapsed, done)}  {text}" : text);
        }
    }

    /// <summary>Nothing in the first seconds, when it would jump about.</summary>
    internal static string Left(TimeSpan elapsed, double done) =>
        elapsed.TotalSeconds < 5 || done < 0.01 ? "" : $", {Words.Duration(elapsed / done - elapsed)} left";

    public void End(string summary)
    {
        lock (_lock)
        {
            if (_live) console.Write(new ControlCode("\r\u001b[2K"));
            // In a narrow window the result goes on below. Cut off, it could hide that something differs.
            var fits = Indent + StepWidth + summary.Length < console.Profile.Width;
            console.Markup($"{new string(' ', Indent)}{_step!.PadRight(StepWidth)}{(fits ? Markup.Escape(summary) : "")}");
            console.WriteLine();
            if (!fits) console.Write(new Padder(new Text(summary), new Padding(Indent * 2, 0, 0, 0)));
            _step = null;
        }
    }

    /// <summary>Ends a step that was interrupted, so that the message about it starts on a line of its own.</summary>
    public void Interrupt()
    {
        lock (_lock)
        {
            if (_step is null) return;
            End("stopped");
        }
    }

    private void Rewrite(string text)
    {
        var room = Math.Max(10, console.Profile.Width - Indent - StepWidth - 1);
        text = Markup.Escape(text.Length > room ? text[..(room - 1)] + "…" : text);
        console.Write(new ControlCode("\r\u001b[2K"));
        console.Markup($"{new string(' ', Indent)}{_step!.PadRight(StepWidth)}[grey]{text}[/]");
    }
}
