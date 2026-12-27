using System.ComponentModel;
using FireUpdater.Reporting;
using Spectre.Console;
using Spectre.Console.Cli;

namespace FireUpdater.Terminal;

internal class SourceSettings : CommandSettings
{
    [CommandArgument(0, "<source>"), Description("A database file, a backup (.fbk), a folder with databases, or SERVER:PATH (SERVER/PORT:PATH)")]
    public string Source { get; init; } = "";

    [CommandOption("--to <VERSION>"), Description("3.0, 4.0 or 5.0"), DefaultValue("5.0")]
    public string To { get; init; } = "5.0";

    [CommandOption("--user <NAME>"), Description("The login for a source on a server. The password comes from FIREUPDATER_PASSWORD, or is asked")]
    public string? User { get; init; }

    [CommandOption("--names-charset <CHARSET>"), Description("The character set old names, comments and code were typed in, such as WIN1252")]
    public string? NamesCharset { get; init; }

    [CommandOption("--text-charset <CHARSET>"), Description("The same for the text in Unicode columns. Tables and columns can have their own: WIN1252;LOG.NOTE=DOS850")]
    public string? TextCharset { get; init; }

    [CommandOption("--empty-library-columns"), Description("Go on without the formulas that need a library that is not here. These columns are empty then, and the report has the commands that bring the formulas back")]
    public bool EmptyLibraryColumns { get; init; }

    [CommandOption("--work <FOLDER>"), Description("Where temporary files go. By default next to the result")]
    public string? Work { get; init; }

    [CommandOption(JsonView.Option), Description("Print every step and the result as lines of JSON, for other programs")]
    public bool Json { get; init; }

    public override ValidationResult Validate() => ValidateCharsets(NamesCharset, TextCharset);

    internal static ValidationResult ValidateCharsets(string? names, string? text)
    {
        if (names?.IndexOfAny([';', '=']) >= 0) return ValidationResult.Error("Names, comments and code can have one character set only.");
        try { _ = (TextCharsets.Parse(names), TextCharsets.Parse(text)); }
        catch (UserException error) { return ValidationResult.Error($"{error.Message} {error.Advice}"); }
        return ValidationResult.Success();
    }

    public UpgradeOptions ToOptions()
    {
        var source = Location.Parse(Source);
        return new UpgradeOptions(source, Engine.ForTarget(To))
        {
            User = User ?? (source.IsServer ? "SYSDBA" : null),
            Password = source.IsServer ? Passwords.Get("FIREUPDATER_PASSWORD", User ?? "SYSDBA", source.Host!) : null,
            NameCharset = NamesCharset?.ToUpperInvariant(), DataCharset = TextCharset?.ToUpperInvariant(), EmptyLibraryColumns = EmptyLibraryColumns,
            WorkFolder = Work is null ? null : Path.GetFullPath(Work),
        };
    }
}

internal sealed class UpgradeSettings : SourceSettings
{
    [CommandOption("--out <TARGET>"), Description("The new file, a folder for it, or SERVER:PATH to create it on a server. By default next to the source")]
    public string? Out { get; init; }

    [CommandOption("--to-user <NAME>"), Description("The login for a result on a server. The password comes from FIREUPDATER_TO_PASSWORD, or is asked")]
    public string? ToUser { get; init; }
}

internal static class Passwords
{
    /// <summary>Never an option: command lines are visible to every program on the machine.</summary>
    public static string Get(string variable, string user, string host)
    {
        if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } password) return password;
        if (Console.IsInputRedirected) throw new UserException($"The password of {user} on {host} is needed.", $"Set the environment variable {variable}.");
        return Prompts.Ask(new TextPrompt<string>($"  Password of {Markup.Escape(user)} on {Markup.Escape(host)}:").Secret(null).AllowEmpty());
    }
}

internal sealed class CheckCommand : AsyncCommand<SourceSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SourceSettings settings, CancellationToken cancel)
    {
        var view = Runner.View(settings.Json);
        try
        {
            if (Directory.Exists(settings.Source)) return await FolderRun.Run([settings.Source], null, settings.ToOptions(), checkOnly: true, view, cancel);
            return Runner.Show(view, await new Upgrader(settings.ToOptions(), view).Check(cancel));
        }
        catch { (view as ConsoleView)?.Interrupt(); throw; }
    }
}

internal sealed class UpgradeCommand : AsyncCommand<UpgradeSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, UpgradeSettings settings, CancellationToken cancel)
    {
        var view = Runner.View(settings.Json);
        try
        {
            if (settings.ToUser is not null && (settings.Out is null || !Location.Parse(settings.Out).IsServer))
                throw new UserException("--to-user is for a result on a server.", "Say where with --out SERVER:PATH, or leave --to-user out.");
            var options = settings.ToOptions();
            if (Directory.Exists(settings.Source)) return await FolderRun.Run([settings.Source], settings.Out, options, checkOnly: false, view, cancel);
            if (settings.Out is not null)
            {
                var output = Location.Parse(settings.Out);
                if (!output.IsServer && Directory.Exists(output.Path)) output = output with { Path = Path.Combine(output.Path, Path.GetFileName(Upgrader.DefaultOutput(options).Path)) };
                options = options with { Output = output };
                if (output.IsServer)
                {
                    var user = settings.ToUser ?? "SYSDBA";
                    options = options with { TargetUser = user, TargetPassword = Passwords.Get("FIREUPDATER_TO_PASSWORD", user, output.Host!) };
                }
            }
            return Runner.Show(view, await new Upgrader(options, view).Upgrade(cancel));
        }
        catch { (view as ConsoleView)?.Interrupt(); throw; }
    }
}

internal sealed class VerifySettings : CommandSettings
{
    [CommandArgument(0, "<before>"), Description("The original: a file, or SERVER:PATH")]
    public string Before { get; init; } = "";

    [CommandArgument(1, "<after>"), Description("The upgraded database: a file, or SERVER:PATH")]
    public string After { get; init; } = "";

    [CommandOption("--user <NAME>"), Description("The login for the original on a server (password: FIREUPDATER_PASSWORD)")]
    public string User { get; init; } = "SYSDBA";

    [CommandOption("--to-user <NAME>"), Description("The login for the upgraded database on a server (password: FIREUPDATER_TO_PASSWORD)")]
    public string ToUser { get; init; } = "SYSDBA";

    [CommandOption("--names-charset <CHARSET>"), Description("The character set the upgrade was given for names and code")]
    public string? NamesCharset { get; init; }

    [CommandOption("--text-charset <CHARSET>"), Description("The character set the upgrade was given for the text in tables")]
    public string? TextCharset { get; init; }

    [CommandOption(JsonView.Option), Description("Print every step and the result as lines of JSON, for other programs")]
    public bool Json { get; init; }

    public override ValidationResult Validate() => SourceSettings.ValidateCharsets(NamesCharset, TextCharset);
}

internal sealed class VerifyCommand : AsyncCommand<VerifySettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, VerifySettings settings, CancellationToken cancel)
    {
        var view = Runner.View(settings.Json);
        try
        {
            var (before, after) = (Location.Parse(settings.Before), Location.Parse(settings.After));
            var login = new UpgradeOptions(before, Engine.V50)
            {
                User = settings.User, TargetUser = settings.ToUser, NameCharset = settings.NamesCharset?.ToUpperInvariant(), DataCharset = settings.TextCharset?.ToUpperInvariant(),
                Password = before.IsServer ? Passwords.Get("FIREUPDATER_PASSWORD", settings.User, before.Host!) : null,
                TargetPassword = after.IsServer ? Passwords.Get("FIREUPDATER_TO_PASSWORD", settings.ToUser, after.Host!) : null,
            };
            var differences = await Verifier.Run(before, after, login, view, cancel);
            var identical = differences.All(difference => difference.Severity != Severity.Error);
            if (view is JsonView)
            {
                JsonView.Write(new { result = new { identical, differences } });
                return identical ? ExitCodes.Done : ExitCodes.NotIdentical;
            }
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine(identical ? "  [green]Identical.[/]" : "  [red]Not identical:[/]");
            ResultView.ShowDifferences(AnsiConsole.Console, differences, inReport: false);
            return identical ? ExitCodes.Done : ExitCodes.NotIdentical;
        }
        catch { (view as ConsoleView)?.Interrupt(); throw; }
    }
}

internal sealed class TestSettings : CommandSettings
{
    [CommandArgument(0, "<database>"), Description("SERVER:PATH or SERVER:ALIAS (SERVER/PORT:PATH)")]
    public string Database { get; init; } = "";

    [CommandOption("--user <NAME>"), Description("The login that programs use (password: FIREUPDATER_PASSWORD)")]
    public string User { get; init; } = "SYSDBA";

    [CommandOption(JsonView.Option), Description("Print the result as JSON, for other programs")]
    public bool Json { get; init; }

    public override ValidationResult Validate() =>
        Database != "" && !Location.Parse(Database).IsServer ? ValidationResult.Error("Give the database as programs reach it: SERVER:PATH or SERVER:ALIAS, for example localhost:sales.") : ValidationResult.Success();
}

internal sealed class TestCommand : AsyncCommand<TestSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, TestSettings settings, CancellationToken cancel)
    {
        var view = Runner.View(settings.Json);
        try
        {
            return await Runner.TestConnection(Location.Parse(settings.Database), settings.User, view, cancel);
        }
        catch { (view as ConsoleView)?.Interrupt(); throw; }
    }
}

internal sealed class UsersSettings : CommandSettings
{
    [CommandArgument(0, "<security-database>"), Description("A copy of the old server's security2.fdb, security3.fdb or security4.fdb, or SERVER:PATH of any database on it")]
    public string Database { get; init; } = "";

    [CommandOption("--user <NAME>"), Description("The administrator's login on a server (password: FIREUPDATER_PASSWORD)")]
    public string User { get; init; } = "SYSDBA";

    [CommandOption("--keep-passwords"), Description("Copy the stored password hashes instead of making new passwords. Needs the security database itself")]
    public bool KeepPasswords { get; init; }

    [CommandOption("--out <FILE>"), Description("The script to write"), DefaultValue("users.sql")]
    public string Out { get; init; } = "users.sql";
}

internal sealed class UsersCommand : AsyncCommand<UsersSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, UsersSettings settings, CancellationToken cancel)
    {
        var view = new ConsoleView(AnsiConsole.Console);
        try { return await Runner.WriteUsers(Location.Parse(settings.Database), settings.User, settings.KeepPasswords, Path.GetFullPath(settings.Out), view, cancel); }
        catch { view.Interrupt(); throw; }
    }
}

internal sealed class SupportSettings : SourceSettings
{
    [CommandOption("--out <FILE>"), Description("The file to write"), DefaultValue("fireupdater-support.txt")]
    public string Out { get; init; } = "fireupdater-support.txt";
}

internal sealed class SupportCommand : AsyncCommand<SupportSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SupportSettings settings, CancellationToken cancel)
    {
        var output = Path.GetFullPath(settings.Out);
        if (Path.Exists(output)) throw new UserException($"{output} already exists.", "Choose another name with --out.");
        if (Directory.Exists(settings.Source)) throw new UserException("A support file is about one database.", "Give the file that makes the trouble.");
        var view = new ConsoleView(AnsiConsole.Console);
        try { await File.WriteAllTextAsync(output, await new SupportFile(view).Write(settings.ToOptions(), cancel), cancel); }
        catch { view.Interrupt(); throw; }
        AnsiConsole.WriteLine();
        AnsiConsole.Write("  Support file   ");
        Runner.WritePath(output);
        AnsiConsole.WriteLine("  It holds versions, steps and messages, and no names, rows or passwords. Read it before you send it.");
        return ExitCodes.Done;
    }
}

internal sealed class SettingsSettings : CommandSettings
{
    [CommandArgument(0, "<folder>"), Description("The folder of the old Firebird, or a copy of its .conf files")]
    public string Folder { get; init; } = "";

    [CommandOption("--to <VERSION>"), Description("3.0, 4.0 or 5.0"), DefaultValue("5.0")]
    public string To { get; init; } = "5.0";
}

internal sealed class SettingsCommand : Command<SettingsSettings>
{
    public override int Execute(CommandContext context, SettingsSettings settings, CancellationToken cancel)
    {
        Runner.WritePath(ServerSettings.Write(Path.GetFullPath(settings.Folder), Engine.ForTarget(settings.To)));
        return ExitCodes.Done;
    }
}

internal static class Runner
{
    /// <summary>Past Spectre.Console, which would break a long path over two lines and make it useless to copy.</summary>
    public static void WritePath(string path) => AnsiConsole.Profile.Out.Writer.WriteLine(path);

    /// <summary>A report that cannot be written does not undo the upgrade, so this never fails.</summary>
    public static string WriteReport(UpgradeResult result)
    {
        try { return Report.Write(result); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return $"could not be written: {error.Message}"; }
    }

    public static async Task<int> WriteUsers(Location source, string user, bool keepPasswords, string output, IProgressView view, CancellationToken cancel)
    {
        if (Path.Exists(output)) throw new UserException($"{output} already exists.", "Choose another name with --out.");
        if (source.IsServer && keepPasswords) throw new UserException("A running server does not give out its passwords.", "Copy its security database (security2.fdb, security3.fdb or security4.fdb) and give that file.");
        var accounts = await UserScript.Read(source, user, source.IsServer ? Passwords.Get("FIREUPDATER_PASSWORD", user, source.Host!) : null, view, cancel);
        await File.WriteAllTextAsync(output, UserScript.Write(accounts, keepPasswords), cancel);
        AnsiConsole.WriteLine();
        AnsiConsole.Write("  Script   ");
        WritePath(output);
        AnsiConsole.WriteLine("  It says at the top how to run it on the new server. It contains passwords: keep it private and delete it after use.");
        return ExitCodes.Done;
    }

    public static async Task<int> TestConnection(Location database, string user, IProgressView view, CancellationToken cancel)
    {
        var outcome = await ConnectionTest.Run(database, user, Passwords.Get("FIREUPDATER_PASSWORD", user, database.Host!), view, cancel);
        if (view is JsonView) JsonView.Write(new { result = outcome });
        else
            ResultView.ShowProblems(AnsiConsole.Console, outcome.Obstacles.Select(obstacle => new Problem(outcome.SignsIn ? ProblemKind.Attention : ProblemKind.Blocks, obstacle.Title, [], obstacle.Advice)), inReport: false);
        return outcome.SignsIn ? ExitCodes.Done : ExitCodes.Failed;
    }

    public static IProgressView View(bool json) => json ? new JsonView() : new ConsoleView(AnsiConsole.Console);

    public static int Code(UpgradeResult result) => result switch
    {
        { Output: not null } => result.Verified ? ExitCodes.Done : ExitCodes.NotIdentical,
        { IsBlocked: true } => ExitCodes.NeedsDecision,
        _ => ExitCodes.Done,
    };

    /// <summary>Shows a finished run, writes its report, and returns the exit code.</summary>
    public static int Show(IProgressView view, UpgradeResult result, bool showProblems = true)
    {
        if (view is JsonView)
        {
            var report = result.Output is null ? null : WriteReport(result);
            JsonView.Write(new { result = Report.Content(result), report, code = Code(result) });
            return Code(result);
        }
        if (showProblems) ResultView.ShowProblems(AnsiConsole.Console, result.Problems, inReport: result.Output is not null);
        ResultView.ShowDifferences(AnsiConsole.Console, result.Differences, inReport: result.Output is not null);
        if (result.Output is { } output)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.Markup(result.Verified ? "  [green]Saved[/]         " : "  [red]Not identical[/] ");
            WritePath(output.ToString());
            AnsiConsole.Write("  Report        ");
            WritePath(WriteReport(result));
            return Code(result);
        }
        AnsiConsole.WriteLine(result.IsBlocked ? "  Nothing was changed or created." : $"  This database can be upgraded. It takes roughly {Words.Duration(result.Duration + result.Estimate)} on this computer.");
        return Code(result);
    }
}
