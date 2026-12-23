using Spectre.Console;

namespace FireUpdater.Terminal;

/// <summary>The name in big letters, lit from below like a flame.</summary>
internal static class Banner
{
    private static readonly string[] Fire =
    [
        "███████╗██╗██████╗ ███████╗",
        "██╔════╝██║██╔══██╗██╔════╝",
        "█████╗  ██║██████╔╝█████╗  ",
        "██╔══╝  ██║██╔══██╗██╔══╝  ",
        "██║     ██║██║  ██║███████╗",
        "╚═╝     ╚═╝╚═╝  ╚═╝╚══════╝",
    ];

    private static readonly string[] Updater =
    [
        "██╗   ██╗██████╗ ██████╗  █████╗ ████████╗███████╗██████╗ ",
        "██║   ██║██╔══██╗██╔══██╗██╔══██╗╚══██╔══╝██╔════╝██╔══██╗",
        "██║   ██║██████╔╝██║  ██║███████║   ██║   █████╗  ██████╔╝",
        "██║   ██║██╔═══╝ ██║  ██║██╔══██║   ██║   ██╔══╝  ██╔══██╗",
        "╚██████╔╝██║     ██████╔╝██║  ██║   ██║   ███████╗██║  ██║",
        " ╚═════╝ ╚═╝     ╚═════╝ ╚═╝  ╚═╝   ╚═╝   ╚══════╝╚═╝  ╚═╝",
    ];

    /// <summary>From the tip of a flame to its base: burgundy, orange, yellow.</summary>
    private static readonly Color[] Flame =
        [new(176, 39, 79), new(200, 58, 62), new(224, 82, 48), new(243, 114, 44), new(249, 162, 74), new(255, 209, 102)];

    private static readonly Color Unlit = new(70, 48, 52);

    public const int Width = 58;

    public static void Show(IAnsiConsole console)
    {
        console.WriteLine();
        if (!console.Profile.Capabilities.Unicode || console.Profile.Width < Width + 4)
        {
            console.MarkupLine("  [bold #F3722C]FireUpdater[/]");
        }
        else
        {
            var lines = Fire.Concat(Updater).ToArray();
            var canAnimate = console.Profile.Capabilities is { Interactive: true, Ansi: true } && console.Profile.Capabilities.ColorSystem != ColorSystem.NoColors
                && !Console.IsInputRedirected && !Console.IsOutputRedirected && Console.WindowHeight > lines.Length + 4;
            if (canAnimate) LightUp(console, lines);
            else Draw(console, lines, litFrom: 0);
        }
        console.WriteLine();
        console.MarkupLine("  Upgrade a Firebird database. Your original is never changed.");
        console.WriteLine();
    }

    /// <summary>Each word catches fire from its base up, once, in under half a second. Any key skips it.</summary>
    private static void LightUp(IAnsiConsole console, string[] lines)
    {
        console.Cursor.Hide();
        for (var litFrom = Fire.Length; litFrom >= 0; litFrom--)
        {
            Draw(console, lines, litFrom);
            if (litFrom == 0) break;
            console.Cursor.MoveUp(lines.Length);
            if (Console.KeyAvailable) { Console.ReadKey(intercept: true); litFrom = 1; continue; }
            Thread.Sleep(60);
        }
        console.Cursor.Show();
    }

    private static void Draw(IAnsiConsole console, string[] lines, int litFrom)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var row = i % Fire.Length;
            console.Write(new Text("  " + lines[i] + Environment.NewLine, new Style(row >= litFrom ? Flame[row] : Unlit)));
        }
    }
}
