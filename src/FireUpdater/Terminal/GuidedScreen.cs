using Spectre.Console;

namespace FireUpdater.Terminal;

/// <summary>What opens without a command: asks one thing at a time, for people who do not know Firebird's tools.</summary>
internal static class GuidedScreen
{
    private const string AFile = "A database file", AServer = "A database on a server", AFolder = "A whole folder",
        Users = "The users of an old server", SignIn = "Nothing, a program cannot sign in to the new server", Leave = "Nothing, close";

    /// <param name="dropped">Files and folders that were dropped on the program.</param>
    public static async Task<int> Run(string[] dropped, CancellationToken cancel)
    {
        var console = AnsiConsole.Console;
        Banner.Show(console);
        var view = new ConsoleView(console);
        var kind = dropped.Length == 0 ? Choose("What do you want to upgrade?", [AFile, AServer, AFolder, Users, SignIn, Leave]) : dropped.Length > 1 || Directory.Exists(dropped[0]) ? AFolder : AFile;
        if (kind == Leave) return ExitCodes.Done;
        _isUsed = true;

        try
        {
            if (kind == AFolder)
            {
                var folders = dropped.Length > 0 ? dropped : [AskFor("Drag the folder here, or type its path:", path => Directory.Exists(Clean(path)) ? null : "There is no such folder.")];
                var version = ChooseVersion(Engine.Targets);
                var output = dropped.Length > 1 || Choose("Where should the new databases go?", ["Next to each one", AnotherFolder]) != AnotherFolder ? null : AskForFolder();
                return await FolderRun.Run([.. folders.Select(Clean)], output, new UpgradeOptions(new Location(null, Clean(folders[0])), version), checkOnly: false, view, cancel, AskForCharset,
                    (ready, time) => Choose($"{Words.Count(ready, "database")} can be upgraded to {version} now, in roughly {Words.Duration(time)} and without more questions. Start?", ["Yes", "No, stop here"]) == "Yes");
            }
            if (kind == Users)
            {
                var source = Location.Parse(AskFor("Drag the old server's security database here (security2.fdb, security3.fdb or security4.fdb), or type SERVER:PATH of any database on it:", text =>
                    Location.Parse(CleanLocation(text)) is { IsServer: false } file && !File.Exists(file.Path) ? $"There is no file {file.Path}." : null) is var answer ? CleanLocation(answer) : "");
                var login = source.IsServer ? AskForUser() : "SYSDBA";
                const string keep = "Keep the old ones";
                var keeps = !source.IsServer && Choose("Which passwords should they have?", ["New ones, written in the script", keep]) == keep;
                return await Runner.WriteUsers(source, login, keeps, Path.Combine(source.IsServer ? Environment.CurrentDirectory : Path.GetDirectoryName(source.Path)!, "users.sql"), view, cancel);
            }
            if (kind == SignIn)
            {
                var (host, path) = AskForDatabase();
                return await Runner.TestConnection(new Location(host, path), AskForUser(), view, cancel);
            }
            var options = AskForPlace(kind == AServer ? AskForServer() : AskForFile(dropped.FirstOrDefault()));
            Upgrader With(UpgradeOptions options) => new(options, view)
            {
                Ask = AskForCharset,
                Confirm = result =>
                {
                    ResultView.ShowProblems(console, result.Problems, inReport: true);
                    return Choose($"Upgrade to {options.Target} now? It takes roughly {Words.Duration(result.Estimate)}.", ["Yes", "No, stop here"]) == "Yes";
                },
            };
            console.WriteLine();
            var upgrader = With(options);
            var result = await upgrader.Upgrade(cancel);
            if (result.NeedsOnlyEmptyColumns)
            {
                ResultView.ShowProblems(console, result.Problems, inReport: false);
                if (Choose("Go on with these columns empty? The report will have the commands that bring them back.", ["Yes", "No, stop here"]) != "Yes") return Runner.Show(view, result, showProblems: false);
                result = await With(upgrader.Options with { EmptyLibraryColumns = true }).Upgrade(cancel);
            }
            if (result.Output is null && !result.IsBlocked)
            {
                console.WriteLine("  Stopped. Nothing was changed or created.");
                return ExitCodes.Done;
            }
            // The problems were shown before the question; showing them again would bury the result.
            return Runner.Show(view, result, showProblems: result.Output is null);
        }
        catch { view.Interrupt(); throw; }
    }

    private static bool _isUsed;

    /// <summary>Started by a double click or a dropped file, the window would close before anyone could read the last message.</summary>
    public static void KeepWindow()
    {
        if (!_isUsed || !OwnsWindow() || Prompts.Cancel.IsCancellationRequested) return;
        AnsiConsole.WriteLine();
        AnsiConsole.WriteLine("  Press any key to close.");
        Console.ReadKey(intercept: true);
    }

    private static UpgradeOptions AskForFile(string? dropped)
    {
        var path = Clean(dropped ?? AskFor("Drag the database file here, or type its path:", text =>
        {
            try { VersionOf(Clean(text)); return null; }
            catch (UserException error) { return $"{error.Message} {error.Advice}"; }
        }));
        var version = VersionOf(path);
        AnsiConsole.MarkupLine($"  [grey]Firebird {version}, {Words.Size(new FileInfo(path).Length)}[/]");
        var newer = Engine.Targets.Where(engine => string.CompareOrdinal(engine.Version, version) > 0).ToArray();
        if (newer.Length == 0) throw new UserException($"This database is already Firebird {version}, the newest version FireUpdater knows.",
            $"Every {version}.x server opens it as it is. To move to {Engine.Targets[^1].Release}, only the server has to be updated.");
        return new UpgradeOptions(new Location(null, path), ChooseVersion(newer));
    }

    private static string VersionOf(string path) => BackupFile.Read(path)?.Engine.Version ?? HeaderPage.Read(path).Version;

    private static UpgradeOptions AskForServer()
    {
        var (host, path) = AskForDatabase();
        var user = AskForUser();
        var password = Passwords.Get("FIREUPDATER_PASSWORD", user, host);
        return new UpgradeOptions(new Location(host, path), ChooseVersion(Engine.Targets)) { User = user, Password = password };
    }

    private static (string Host, string Path) AskForDatabase() =>
        (AskFor("Server name or address (add /PORT if it is not 3050):", _ => null), AskFor("Path or alias of the database on that server:", _ => null));

    private static string AskForUser() => Prompts.Ask(new TextPrompt<string>("  User:").DefaultValue("SYSDBA"));

    private const string AnotherFolder = "In another folder";

    private static string AskForFolder() =>
        Clean(AskFor("Drag the folder here, or type its path:", path => Directory.Exists(Clean(path)) ? null : "There is no such folder."));

    /// <summary>Most people take the first answer, which needs no other.</summary>
    private static UpgradeOptions AskForPlace(UpgradeOptions options)
    {
        const string usual = "Here", onServer = "On a server", temporary = "First, put temporary files on another disk";
        var place = Upgrader.DefaultOutput(options);
        while (true)
        {
            switch (Choose($"Where should the new database go? Usually {place.Path}", [usual, AnotherFolder, onServer, temporary]))
            {
                case usual: return options with { Output = place };
                case AnotherFolder: return options with { Output = place with { Path = Path.Combine(AskForFolder(), Path.GetFileName(place.Path)) } };
                case onServer:
                    var (host, path) = AskForDatabase();
                    var user = AskForUser();
                    return options with { Output = new Location(host, path), TargetUser = user, TargetPassword = Passwords.Get("FIREUPDATER_TO_PASSWORD", user, host) };
                default:
                    options = options with { WorkFolder = AskForFolder() };
                    break;
            }
        }
    }

    private static string? AskForCharset(CharsetQuestion question)
    {
        if (!question.AboutNames && question.Columns is { Count: > 1 } columns)
        {
            const string different = "No, ask me for each";
            if (Choose($"{columns.Count} columns hold text in another character set than they say. Did it all come from the same programs?", ["Yes, or I am not sure", different]) == different)
            {
                var answers = new List<string>();
                foreach (var column in columns)
                {
                    AnsiConsole.WriteLine();
                    AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(column)}[/]");
                    if (AskForOne(question with { Samples = question.Samples.Where(sample => sample.Where == column).ToList() }) is not { } answer) return null;
                    answers.Add($"{column}={answer}");
                }
                return string.Join(';', answers);
            }
        }
        return AskForOne(question);
    }

    private static string? AskForOne(CharsetQuestion question)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine(question.AboutNames
            ? "  [bold]Some names, comments or code were stored without saying in which character set.[/]"
            : "  [bold]Some text columns hold text in another character set than they say.[/]");
        AnsiConsole.WriteLine("  Pick the line that reads correctly. A wrong choice changes the accented letters for good in the new database.");
        AnsiConsole.WriteLine();

        var charsets = new[] { question.Suggestion, "WIN1252", "WIN1250", "WIN1251", "WIN1253", "WIN1254", "DOS850", "DOS437", "ISO8859_2" }.Distinct().ToArray();
        // The words around the first letters outside ASCII are what a person can judge.
        var samples = question.Samples.DistinctBy(sample => Convert.ToHexString(sample.Bytes)).Take(4).ToList();
        string Line(string charset) => string.Join("  ", samples.Select(sample => Excerpt(question.Preview(sample, charset))));
        const string other = "Another character set", stop = "I do not know, stop here";
        var choice = Prompts.Ask(new SelectionPrompt<string>().PageSize(14).AddChoices([.. charsets, other, stop])
            .UseConverter(item => Markup.Escape(charsets.Contains(item) ? $"{item,-10} {Line(item)}" : item)));
        if (choice == stop) return null;
        if (choice == other)
            choice = AskFor("Its Firebird name:", name => TextRepair.ForCharset(name.Trim()) is null ? $"Known: {string.Join(", ", TextRepair.Charsets)}" : null).Trim().ToUpperInvariant();
        AnsiConsole.MarkupLine($"  [grey]{choice}[/]");
        return choice;
    }

    internal static string Excerpt(string text)
    {
        var at = Math.Max(0, text.AsSpan().IndexOfAnyExceptInRange('\0', '\u007F'));
        var start = Math.Max(0, at - 12);
        return text.Substring(start, Math.Min(28, text.Length - start)).Trim();
    }

    private static Engine ChooseVersion(Engine[] engines)
    {
        var choices = engines.Reverse().ToArray();
        var chosen = Prompts.Ask(new SelectionPrompt<Engine>().Title("  Upgrade to which version?").AddChoices(choices)
            .UseConverter(engine => engine == choices[0] ? $"{engine} (newest)" : engine.ToString()));
        AnsiConsole.MarkupLine($"  Upgrade to    [bold]{chosen}[/]");
        return chosen;
    }

    private static string Choose(string title, string[] choices) => Prompts.Ask(new SelectionPrompt<string>().Title("  " + title).AddChoices(choices));

    private static string AskFor(string question, Func<string, string?> problem)
    {
        AnsiConsole.WriteLine("  " + question);
        return Prompts.Ask(new TextPrompt<string>("  >").Validate(text =>
            problem(text) is { } message ? ValidationResult.Error($"  [red]{Markup.Escape(message)}[/]") : ValidationResult.Success()));
    }

    /// <summary>A path, or SERVER:PATH, which must not be taken for a path here.</summary>
    private static string CleanLocation(string text) => Location.Parse(text) is { IsServer: true } ? text.Trim() : Clean(text);

    /// <summary>A file dragged into a terminal arrives in quotes when its path has spaces; PowerShell adds an ampersand.</summary>
    internal static string Clean(string path) => Path.GetFullPath(path.Trim().TrimStart('&').Trim().Trim('"', '\''));

    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern uint GetConsoleProcessList(uint[] processes, uint count);

    /// <summary>True when no shell shares this console, so it closes with the program.</summary>
    private static bool OwnsWindow() => !Console.IsInputRedirected && GetConsoleProcessList(new uint[2], 2) == 1;
}
