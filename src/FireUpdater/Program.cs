using System.Runtime.InteropServices;
using System.Text;
using FireUpdater;
using FireUpdater.Reporting;
using FireUpdater.Terminal;
using Spectre.Console;
using Spectre.Console.Cli;

Running.WithoutErrorWindows();
if (args is [WorkerProcess.Argument]) WorkerProcess.Serve();

Console.OutputEncoding = Encoding.UTF8;
if (Console.IsOutputRedirected)
{
    // A file or another program has no line width and no colours. Spectre turns colours on by itself on build servers.
    AnsiConsole.Profile.Width = 1000;
    AnsiConsole.Profile.Capabilities.Ansi = false;
    AnsiConsole.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
}
using var cancel = new CancellationTokenSource();
using var finished = new ManualResetEventSlim();
Prompts.Cancel = cancel.Token;
Console.CancelKeyPress += (_, press) =>
{
    // The program ends by itself after removing its temporary files.
    press.Cancel = true;
    cancel.Cancel();
};
// Closing the window or shutting Windows down ends the program when this returns, or after five seconds.
void EndSoon(PosixSignalContext signal)
{
    cancel.Cancel();
    finished.Wait(4500);
}
using var windowClosed = PosixSignalRegistration.Create(PosixSignal.SIGHUP, EndSoon);
using var shutdown = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
{
    WorkArea.KeepsProgress = true;
    EndSoon(signal);
});

try
{
    // Without a command, or with a file dropped on the program, a person is at the keyboard.
    if (args.Length == 0 && !Console.IsInputRedirected && !Console.IsOutputRedirected) return await GuidedScreen.Run([], cancel.Token);
    if (args is [var dropped] && (File.Exists(dropped) || Directory.Exists(dropped))) return await GuidedScreen.Run([dropped], cancel.Token);
    // Windows passes full paths. Anything else could be a command with a folder of the same name.
    if (args.Length > 1 && args.All(path => Path.IsPathFullyQualified(path) && (File.Exists(path) || Directory.Exists(path)))) return await GuidedScreen.Run(args, cancel.Token);

    var app = new CommandApp();
    app.Configure(config =>
    {
        config.SetApplicationName("fireupdater");
        config.SetApplicationVersion(typeof(Engine).Assembly.GetName().Version!.ToString(3));
        config.PropagateExceptions();
        config.UseStrictParsing(); // an option with a typing mistake would be ignored without a word
        config.AddCommand<UpgradeCommand>("upgrade").WithDescription("Upgrade a database, or a folder of them, and verify the result").WithExample("upgrade", "sales.fdb", "--to", "5.0").WithExample("upgrade", "server:C:\\data\\sales.fdb", "--out", "D:\\new\\sales.fdb");
        config.AddCommand<CheckCommand>("check").WithDescription("Find what would go wrong, without creating anything").WithExample("check", "sales.fdb", "--to", "5.0");
        config.AddCommand<VerifyCommand>("verify").WithDescription("Compare two databases of any version, row by row").WithExample("verify", "sales.fdb", "sales.fb50.fdb");
        config.AddCommand<TestCommand>("test").WithDescription("Sign in at a server as programs do, and explain what is in the way").WithExample("test", "newserver:sales", "--user", "MARIA");
        config.AddCommand<SettingsCommand>("settings").WithDescription("Show which aliases and settings of an old server the new one needs").WithExample("settings", @"C:\Firebird_2_5");
        config.AddCommand<SupportCommand>("support").WithDescription("Check a database and write what a bug report needs, without names or data").WithExample("support", "sales.fdb");
        config.AddCommand<UsersCommand>("users").WithDescription("Turn an old server's accounts into a script for the new one").WithExample("users", "security2.fdb");
    });
    return await app.RunAsync(args, cancel.Token);
}
catch (OperationCanceledException)
{
    if (args.Contains(JsonView.Option)) JsonView.Error("Stopped.", null, ExitCodes.Cancelled);
    else
    {
        AnsiConsole.WriteLine();
        AnsiConsole.WriteLine("  Stopped. The original is unchanged and the temporary files are gone.");
    }
    return ExitCodes.Cancelled;
}
catch (UserException error)
{
    return Fail(error.Message, error.Advice, error.ExitCode);
}
catch (CommandParseException error)
{
    return Fail(error.Message, "fireupdater --help shows the commands, and fireupdater upgrade --help the options of one.", ExitCodes.Failed);
}
catch (Exception error) when (error is FirebirdException or IOException or UnauthorizedAccessException or CommandAppException)
{
    return Fail(error.Message, UserException.AdviceFor(error), ExitCodes.Failed);
}
catch (Exception error)
{
    return Fail($"Something unexpected went wrong: {error.Message}", ErrorLog.Write(error.ToString()), ExitCodes.Failed);
}
finally
{
    finished.Set();
    GuidedScreen.KeepWindow();
}

int Fail(string message, string? advice, int code)
{
    if (args.Contains(JsonView.Option))
    {
        JsonView.Error(message, advice, code);
        return code;
    }
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine($"  [red]{Markup.Escape(message)}[/]");
    if (!string.IsNullOrEmpty(advice)) AnsiConsole.WriteLine("  " + advice.ReplaceLineEndings(Environment.NewLine + "  "));
    return code;
}
