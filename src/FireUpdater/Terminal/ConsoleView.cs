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
    private string? _step;

    public void Begin(string step)
    {
        lock (_lock)
        {
            _step = step;
            _sinceUpdate.Restart();
            if (_live) Rewrite("working", "grey");
        }
    }

    public void Detail(string text)
    {
        lock (_lock)
        {
            // Ten updates a second is all an eye can follow; more would slow the work down.
            if (!_live || _step is null || _sinceUpdate.ElapsedMilliseconds < 100) return;
            _sinceUpdate.Restart();
            Rewrite(text, "grey");
        }
    }

    public void End(string summary)
    {
        lock (_lock)
        {
            if (_live) Rewrite(summary, null);
            else console.Markup($"{new string(' ', Indent)}{_step!.PadRight(StepWidth)}{Markup.Escape(summary)}");
            console.WriteLine();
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

    private void Rewrite(string text, string? style)
    {
        var room = Math.Max(10, console.Profile.Width - Indent - StepWidth - 1);
        text = Markup.Escape(text.Length > room ? text[..(room - 1)] + "…" : text);
        console.Write(new ControlCode("\r\u001b[2K"));
        console.Markup($"{new string(' ', Indent)}{_step!.PadRight(StepWidth)}{(style is null ? text : $"[{style}]{text}[/]")}");
    }
}
