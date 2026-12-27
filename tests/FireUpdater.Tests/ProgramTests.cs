using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using FireUpdater.Reporting;
using FireUpdater.Terminal;

namespace FireUpdater.Tests;

/// <summary>The program as people and scripts run it.</summary>
public sealed class ProgramTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private readonly Dictionary<string, string> _environment = [];

    private async Task<(int Code, string Output)> Run(params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "fireupdater.exe"), arguments)
            { WorkingDirectory = _folder.Path, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, CreateNoWindow = true };
        foreach (var (name, value) in _environment) info.Environment[name] = value;
        info.Environment["GITHUB_ACTIONS"] = "true"; // makes Spectre write colours into files unless the program prevents it
        using var process = Process.Start(info)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(TestFolder.Cancel);
        var errors = process.StandardError.ReadToEndAsync(TestFolder.Cancel);
        await process.WaitForExitAsync(TestFolder.Cancel);
        return (process.ExitCode, await output + await errors);
    }

    [Fact]
    public async Task Upgrade_saves_the_database_and_a_report()
    {
        _folder.Fixture("fb20-clean");

        var (code, output) = await Run("upgrade", "fb20-clean.fdb", "--to", "4.0");

        Assert.Equal(ExitCodes.Done, code);
        Assert.Contains(_folder.File("fb20-clean.fb40.fdb"), output); // in one piece, so it can be copied
        Assert.DoesNotContain("\u001b", output);
        Assert.Contains("every row is identical", await File.ReadAllTextAsync(_folder.File("fb20-clean.fb40.report.html"), TestFolder.Cancel));
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(_folder.File("fb20-clean.fb40.report.json"), TestFolder.Cancel));
        Assert.True(report.RootElement.GetProperty("verified").GetBoolean());
    }

    [Fact]
    public async Task Exit_codes_tell_scripts_what_happened()
    {
        _folder.Fixture("fb20-nulls");
        _folder.Fixture("fb20-clean");
        _folder.Fixture("fb21-clean");
        Assert.Equal(ExitCodes.NeedsDecision, (await Run("upgrade", "fb20-nulls.fdb")).Code);
        Assert.Equal(ExitCodes.Done, (await Run("check", "fb20-clean.fdb")).Code);
        Assert.Equal(ExitCodes.Done, (await Run("verify", "fb20-clean.fdb", "fb20-clean.fdb")).Code);
        Assert.Equal(ExitCodes.NotIdentical, (await Run("verify", "fb20-clean.fdb", "fb20-nulls.fdb")).Code);
        Assert.Equal(ExitCodes.Failed, (await Run("upgrade", "missing.fdb")).Code);
        Assert.Equal(ExitCodes.Failed, (await Run("upgrade", "fb20-clean.fdb", "--to", "2.5")).Code);
        Assert.Equal(ExitCodes.Failed, (await Run("upgrade")).Code);
        Assert.Equal(["fb20-clean.fdb", "fb20-nulls.fdb", "fb21-clean.fdb"], _folder.Contents);
    }

    [Fact]
    public async Task The_exact_release_may_be_given_too()
    {
        _folder.Fixture("fb20-clean");

        // Fails when a new kit is taken without telling anybody: the guide names the release.
        Assert.Equal("5.0.5", Engine.V50.Release);
        var (code, output) = await Run("upgrade", "fb20-clean.fdb", "--to", "5.0.5", "--out", "out.fdb");
        Assert.True(code == ExitCodes.Done, output);
        Assert.Contains("all identical", output);

        // One that is not shipped is not taken for another in silence, and neither is a database that needs nothing.
        (code, output) = await Run("check", "fb20-clean.fdb", "--to", "5.0.4");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("FireUpdater brings Firebird 5.0.5, not 5.0.4.", output);
        (code, output) = await Run("upgrade", "out.fdb", "--to", "5.0.5");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("already Firebird 5.0", output);
        Assert.Contains("To move to 5.0.5, only the server has to be updated.", string.Join(' ', output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    /// <summary>Heard before the work: with a large database that would be hours later.</summary>
    [Theory]
    [InlineData("Unknown option 'fast'", "upgrade", "a.fdb", "--fast")]
    [InlineData("--help shows the commands", "a.fdb", "--to", "4.0")]
    [InlineData("Unknown option 'names-charest'", "upgrade", "a.fdb", "--names-charest", "WIN1252")]
    [InlineData("cannot be the name", "upgrade", "a.fdb", "--out", "a|b?.fdb")]
    [InlineData("cannot be the name", "upgrade", "a.fdb", "--out", ".\\b.fdb:hidden")]
    [InlineData("cannot be the name", "upgrade", "a.fdb", "--out", "nul")]
    [InlineData("There is no file", "verify", "a.fdb", "none.fdb")]
    [InlineData("is a file", "upgrade", ".", "--out", "a.fdb")]
    [InlineData("go to a folder, not to a server", "upgrade", ".", "--out", "localhost:C:\\new")]
    [InlineData("--to-user is for a result on a server", "upgrade", "a.fdb", "--to-user", "JOE")]
    [InlineData("already exists", "upgrade", "a.fdb", "--out", "a.fdb")]
    [InlineData("Create it first", "upgrade", "a.fdb", "--out", "none\\b.fdb")]
    [InlineData("Create it first", "upgrade", "a.fdb", "--work", "none")]
    [InlineData("\"2.5\" is not a version FireUpdater can upgrade to", "upgrade", "a.fdb", "--to", "2.5")]
    [InlineData("\"6.0\" is not a version FireUpdater can upgrade to", "check", "a.fdb", "--to", "6.0")]
    [InlineData("No database was given", "check", "")]
    [InlineData("already exists", "support", "a.fdb", "--out", "a.fdb")]
    [InlineData("A support file is about one database", "support", ".")]
    [InlineData("a.fdb has no user accounts", "users", "a.fdb")]
    [InlineData("already exists", "users", "a.fdb", "--out", "a.fdb")]
    [InlineData("does not give out its passwords", "users", "localhost:x.fdb", "--keep-passwords")]
    [InlineData("There is no aliases.conf, databases.conf or firebird.conf", "settings", ".")]
    [InlineData("KLINGON is not a character set FireUpdater can convert from", "check", "a.fdb", "--text-charset", "KLINGON")]
    [InlineData("There is no table or column NOTES.TXT", "check", "a.fdb", "--text-charset", "WIN1252;NOTES.TXT=DOS850")]
    [InlineData("KLINGON is not a character set FireUpdater can convert from", "upgrade", "a.fdb", "--names-charset", "KLINGON")]
    public async Task What_cannot_work_is_refused_at_once(string expected, params string[] arguments)
    {
        _folder.Fixture("fb20-clean", "a.fdb");

        var (code, output) = await Run(arguments);

        Assert.True(code == ExitCodes.Failed, output);
        Assert.Contains(expected, output);
        Assert.DoesNotContain("tables", output);
        Assert.Equal(["a.fdb"], _folder.Contents);
    }

    [Fact]
    public async Task A_folder_without_databases_is_said_to_be_one()
    {
        await File.WriteAllTextAsync(_folder.File("notes.txt"), "nothing", TestFolder.Cancel);

        var (code, output) = await Run("upgrade", ".");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("There are no databases in .", output);
    }

    [Fact]
    public async Task The_result_may_be_put_in_a_folder()
    {
        _folder.Fixture("fb20-clean");
        Directory.CreateDirectory(_folder.File("new"));

        var (code, output) = await Run("upgrade", "fb20-clean.fdb", "--out", "new");

        Assert.True(code == ExitCodes.Done, output);
        Assert.Equal(["fb20-clean.fb50.fdb", "fb20-clean.fb50.report.html", "fb20-clean.fb50.report.json"], Directory.GetFiles(_folder.File("new")).Select(Path.GetFileName).Order());

        // A folder that is called like the file: said before the work, not after it.
        Directory.CreateDirectory(_folder.File("fb20-clean.fb50.fdb"));
        (code, output) = await Run("upgrade", "fb20-clean.fdb");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("already exists", output);
        Assert.DoesNotContain("Copy", output);
    }

    [Fact]
    public async Task Other_programs_get_a_line_of_json_for_everything()
    {
        _folder.Fixture("fb20-charset", "in.fdb");
        _folder.Fixture("fb20-clean");
        static List<JsonElement> Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => JsonDocument.Parse(line).RootElement).ToList();

        var (code, output) = await Run("check", "in.fdb", "--json");
        var last = Lines(output)[^1];
        Assert.Equal(ExitCodes.NeedsDecision, code);
        Assert.Equal(code, last.GetProperty("code").GetInt32());
        var question = last.GetProperty("result").GetProperty("problems").EnumerateArray().Select(problem => problem.GetProperty("question")).First(question => question.ValueKind == JsonValueKind.Object);
        Assert.Equal("--names-charset", question.GetProperty("option").GetString());
        Assert.NotEmpty(question.GetProperty("previews").GetProperty("WIN1252").EnumerateArray());

        (code, output) = await Run("upgrade", "fb20-clean.fdb", "--json");
        var lines = Lines(output);
        Assert.Equal(ExitCodes.Done, code);
        Assert.Equal(["Copy", "Read", "Check", "Convert", "Repair", "Verify"], lines.Where(line => line.TryGetProperty("summary", out _)).Select(line => line.GetProperty("step").GetString()));
        Assert.True(lines[^1].GetProperty("result").GetProperty("verified").GetBoolean());
        Assert.True(File.Exists(lines[^1].GetProperty("report").GetString()));

        (code, output) = await Run("verify", "fb20-clean.fdb", "fb20-clean.fb50.fdb", "--json");
        Assert.Equal(ExitCodes.Done, code);
        Assert.True(Lines(output)[^1].GetProperty("result").GetProperty("identical").GetBoolean());

        (code, output) = await Run("check", "missing.fdb", "--json");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("missing.fdb", Assert.Single(Lines(output)).GetProperty("error").GetString());

        (code, output) = await Run("upgrade", ".", "--out", "out", "--json");
        lines = Lines(output);
        Assert.Equal(ExitCodes.NeedsDecision, code);
        Assert.Equal(2, lines[^1].GetProperty("databases").GetArrayLength());
    }

    [Fact]
    public async Task A_folder_goes_on_after_a_failure_and_skips_what_is_done()
    {
        Directory.CreateDirectory(_folder.File("in/deeper"));
        _folder.Fixture("fb20-clean", "in/deeper/good.fdb");
        _folder.Fixture("fb20-nulls", "in/bad.fdb");
        await File.WriteAllTextAsync(_folder.File("in/junk.gdb"), "no database", TestFolder.Cancel);

        var (code, output) = await Run("upgrade", "in", "--out", "out");
        Assert.Equal(ExitCodes.NeedsDecision, code);
        Assert.Contains("not a Firebird database", output);
        Assert.True(File.Exists(_folder.File("out/deeper/good.fb50.fdb")));
        Assert.False(File.Exists(_folder.File("out/bad.fb50.fdb")));

        Assert.Contains("already done", (await Run("upgrade", "in", "--out", "out")).Output);
    }

    [Fact]
    public async Task A_server_password_is_never_asked_from_a_script()
    {
        var (code, output) = await Run("upgrade", "server:C:\\data\\x.fdb");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("FIREUPDATER_PASSWORD", output);
    }

    [Theory]
    [InlineData("año 2009 (cópia).fdb"), InlineData("with 'quote' & ampersand.fdb")]
    public async Task Awkward_file_names_work(string name)
    {
        _folder.Fixture("fb20-clean", name);
        var (code, output) = await Run("upgrade", name);
        Assert.True(code == ExitCodes.Done, output);
        Assert.True(File.Exists(_folder.File(Path.GetFileNameWithoutExtension(name) + ".fb50.fdb")));
    }

    [Theory]
    [InlineData(1024), InlineData(16384)]
    public async Task Any_page_size_works(int pageSize)
    {
        await _folder.Sql("2.5", _folder.File("s.fdb"), "create table t (id integer not null primary key, name varchar(60)); create index ix on t (name); insert into t values (1, 'x');", create: $"page_size {pageSize}");
        var result = await _folder.Upgrade(_folder.Options(_folder.File("s.fdb")));
        Assert.True(result.Verified, UpgradeTests.Describe(result));
    }

    [Theory]
    [InlineData(42, 0x0400, "nbackup"), InlineData(42, 0x0001, "shadow"), InlineData(18, 9, "older than Firebird 1.0"), InlineData(18, 14, "newer than 5.0")]
    public void Files_that_cannot_be_copied_safely_are_refused(int offset, int bits, string why)
    {
        var file = _folder.Fixture("fb20-clean");
        var bytes = File.ReadAllBytes(file);
        if (offset == 18) (bytes[18], bytes[19]) = ((byte)bits, 0x80);
        else { bytes[offset] |= (byte)bits; bytes[offset + 1] |= (byte)(bits >> 8); }
        File.WriteAllBytes(file, bytes);

        var error = Assert.Throws<UserException>(() => HeaderPage.Read(file));
        Assert.Contains(why, error.Message);
    }

    [Fact]
    public async Task A_password_is_in_no_command_line_and_in_no_file()
    {
        const string password = "Xq7-only-here";
        using var server = new PrivateServer("Firebird-5.0", $"create user KEEPER password '{password}' using plugin Srp grant admin role;\ncommit;\n");
        _environment["FIREUPDATER_PASSWORD"] = _environment["FIREUPDATER_TO_PASSWORD"] = password;
        // Everything that is ever written goes to the folder of this test.
        _environment["TEMP"] = _environment["TMP"] = Directory.CreateDirectory(_folder.File("temp")).FullName;
        var there = $"{server.Host}:{server.PathOf("sales.fdb")}";
        _folder.Fixture("fb20-udf");
        await _folder.Sql("4.0", server.PathOf("older.fdb"), "create table t (id integer);", create: "");

        using var watched = new CommandLines();
        List<(int Code, string Output)> runs =
        [
            await Run("upgrade", "fb20-udf.fdb", "--out", there, "--to-user", "KEEPER", "--json"),
            await Run("verify", there, there, "--user", "KEEPER", "--to-user", "KEEPER"),
            await Run("test", there, "--user", "KEEPER"),
            await Run("users", there, "--user", "KEEPER"),
            await Run("support", there, "--user", "KEEPER", "--to", "5.0"),
            await Run("upgrade", "fb20-udf.fdb", "--to", "4.0", "--out", $"{there}2", "--to-user", "KEEPER"), // the wrong version
        ];
        var lines = watched.End();

        Assert.True(runs.Take(2).All(run => run.Code == ExitCodes.Done), string.Join("\n", runs.Take(2).Select(run => $"{run.Code}: {run.Output}")));
        Assert.Equal(ExitCodes.Failed, runs[^1].Code);
        Assert.Contains(lines, line => line.Contains("gbak", StringComparison.Ordinal) && line.Contains("sales.fdb", StringComparison.Ordinal)); // it does see them
        Assert.DoesNotContain(lines, line => line.Contains(password, StringComparison.Ordinal));
        Assert.All(runs, run => Assert.DoesNotContain(password, run.Output));
        foreach (var file in Directory.EnumerateFiles(_folder.Path, "*", SearchOption.AllDirectories))
            Assert.False((await File.ReadAllBytesAsync(file, TestFolder.Cancel)).AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(password)) >= 0, file);
    }

    /// <summary>An older Firebird on the same computer leaves such variables, and they change what a Firebird program does.</summary>
    [Theory]
    [InlineData("fb20-udf"), InlineData("fb15-old"), InlineData("fb21-employee")]
    public async Task Settings_for_another_Firebird_do_not_matter(string fixture)
    {
        _folder.Fixture(fixture);
        foreach (var name in new[] { "FIREBIRD", "FIREBIRD_LOCK", "FIREBIRD_MSG", "FIREBIRD_TMP", "INTERBASE" }) _environment[name] = @"C:\nowhere";
        foreach (var name in new[] { "ISC_USER", "ISC_PASSWORD", "ISC_PATH", "ISC_CP", "FB_EXPECTED_DB" }) _environment[name] = "nothing";

        var (code, output) = await Run("upgrade", fixture + ".fdb", "--names-charset", "WIN1252", "--text-charset", "WIN1252");

        Assert.True(code == ExitCodes.Done, output);
        Assert.Contains("identical", output);
    }

    /// <summary>A command in the guide that does not exist is worse than none, and one that is not there cannot be found.</summary>
    [Fact]
    public async Task The_guide_and_the_program_know_the_same_commands()
    {
        var guide = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "user-guide.md"), TestFolder.Cancel) + await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "README.md"), TestFolder.Cancel);
        var written = Regex.Matches(guide, @"fireupdater ([a-z]+)\b([^`\r\n]*)").ToLookup(match => match.Groups[1].Value, match => match.Groups[2].Value);
        var known = Regex.Matches((await Run("--help")).Output.Split("COMMANDS:")[1], @"(?m)^    ([a-z]+) ").Select(match => match.Groups[1].Value).ToList();

        Assert.NotEmpty(known);
        Assert.Equal(known.Order(), written.Select(command => command.Key).Order());
        var helps = await Task.WhenAll(known.Select(async command => (Command: command, Text: (await Run(command, "--help")).Output)));
        foreach (var (command, text) in helps)
            foreach (Match option in written[command].SelectMany(rest => Regex.Matches(rest, "--[a-z-]+")))
                Assert.True(text.Contains($"{option.Value} ", StringComparison.Ordinal), $"The guide has {command} {option.Value}, which does not exist.");
        // Options that are only mentioned.
        var options = string.Join('\n', helps.Select(help => help.Text)) + " --no-build --filter-class --help ";
        foreach (Match option in Regex.Matches(guide, "`(--[a-z-]+)")) Assert.True(options.Contains($"{option.Groups[1].Value} ", StringComparison.Ordinal), $"The guide has {option.Groups[1].Value}, which does not exist.");
    }

    /// <summary>People send it to strangers.</summary>
    [Fact]
    public async Task A_support_file_tells_about_the_problem_and_nothing_private()
    {
        await _folder.Sql("2.5", _folder.File("secretfile.fdb"), """
            create table secrettable (secretcolumn integer not null primary key, "Secret Name" varchar(30), state varchar(20));
            create table child (id integer, parent integer references secrettable);
            create procedure secretproc returns (offset integer) as begin suspend; end^
            insert into secrettable values (1, 'SECRETVALUE', 'secretstate')^
            commit^
            alter table secrettable add constraint secretrule check (state <> 'secretstate')^
            alter table secrettable add secretnew varchar(5) not null^
            comment on table secrettable is 'secretcomment'^
            """.Replace("create procedure", "set term ^;\ncreate procedure") + "set term ;^", create: "");

        var (code, output) = await Run("support", "secretfile.fdb");
        var text = await File.ReadAllTextAsync(_folder.File("fireupdater-support.txt"), TestFolder.Cancel);

        Assert.Equal(ExitCodes.Done, code);
        Assert.Contains("structure 11.2", text);
        Assert.Contains("must not be empty", text);
        Assert.Contains("break the rule", text);
        Assert.Contains("stopped", text);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.UserName, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ExitCodes.Failed, (await Run("support", "secretfile.fdb")).Code); // never over an older one

        await File.WriteAllTextAsync(_folder.File("secretnote.txt"), "secret", TestFolder.Cancel);
        await Run("support", "secretnote.txt", "--out", "second.txt");
        text = await File.ReadAllTextAsync(_folder.File("second.txt"), TestFolder.Cancel);
        Assert.Contains("is not a Firebird database", text);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The program reads the header itself, before any engine does.</summary>
    [Fact]
    public void Headers_without_sense_are_refused_or_read_but_never_break_the_program()
    {
        var file = _folder.Fixture("fb20-clean");
        var good = File.ReadAllBytes(file)[..1024];
        var random = new Random(1);
        for (var i = 0; i < 500; i++)
        {
            var bytes = good.ToArray();
            // Mostly a few wrong bytes, which get past the first checks; sometimes nothing right, or an end too early.
            if (i % 10 == 0) random.NextBytes(bytes.AsSpan(1));
            else for (var n = random.Next(1, 30); n > 0; n--) bytes[random.Next(1, n % 2 == 0 ? 132 : 1024)] = (byte)random.Next(256);
            if (i % 20 == 1) bytes = bytes[..random.Next(1024)];
            File.WriteAllBytes(file, bytes);
            var isDatabase = HeaderPage.IsDatabase(file);
            try
            {
                var header = HeaderPage.Read(file);
                Assert.True(isDatabase && BackupFile.Read(file) is null && header.OdsMajor is >= 10 and <= 13 && header.Dialect is 1 or 3);
            }
            catch (UserException error) { Assert.NotEmpty(error.Message); }
        }
    }

    [Theory]
    [InlineData(12), InlineData(15), InlineData(18)]
    public void An_InterBase_file_is_called_by_its_name(int structure)
    {
        var file = _folder.Fixture("fb20-clean");
        var bytes = File.ReadAllBytes(file);
        (bytes[18], bytes[19]) = ((byte)structure, 0);
        File.WriteAllBytes(file, bytes);

        Assert.Contains("InterBase", Assert.Throws<UserException>(() => HeaderPage.Read(file)).Message);
    }

    /// <summary>The header notes on what a file was made: with 2.x one number, later the processor, system, compiler, byte order and minor version.</summary>
    [Theory]
    [InlineData("2.5", true, 19, 0), InlineData("2.5", true, 28, 0)] // Linux with 32 and 64 bits
    [InlineData("3.0", true, 0, 0, 0, 0), InlineData("3.0", true, 0, 1, 1, 0), InlineData("3.0", true, 1, 1, 1, 0), InlineData("4.0", true, 0, 1, 1, 0), InlineData("4.0", true, 1, 1, 1, 0)] // Windows and Linux
    [InlineData("3.0", true, 7, 1, 1, 0, 2), InlineData("3.0", true, 1, 2, 1, 0, 2), InlineData("4.0", true, 7, 1, 1, 0), InlineData("4.0", true, 1, 2, 1, 0)] // ARM, macOS
    [InlineData("3.0", false, 3, 1, 1, 1, 2), InlineData("4.0", false, 3, 1, 1, 1)] // PowerPC, where numbers are stored the other way round
    public async Task Files_from_other_computers_are_taken_or_explained(string engine, bool works, params int[] made)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, "create table t (id integer not null primary key, v varchar(20), d double precision); insert into t values (1, 'x', 0.1);", create: "");
        var bytes = await File.ReadAllBytesAsync(source, TestFolder.Cancel);
        made.Select(number => (byte)number).ToArray().CopyTo(bytes, 60);
        await File.WriteAllBytesAsync(source, bytes, TestFolder.Cancel);

        if (works)
        {
            var result = await _folder.Upgrade(_folder.Options(source));
            Assert.True(result.Verified, UpgradeTests.Describe(result));
            return;
        }
        var (code, output) = await Run("upgrade", "source.fdb");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("a backup can be read on every computer", string.Join(' ', output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    /// <summary>Firebird 1.5 only: FireUpdater would back up the first file and miss the others.</summary>
    [Fact]
    public void An_old_database_in_several_files_goes_through_a_backup()
    {
        var file = _folder.Fixture("fb15-old");
        var bytes = File.ReadAllBytes(file);
        byte[] next = [3, 5, .. "b.fdb"u8];
        bytes.AsSpan(96, 512).ToArray().CopyTo(bytes, 96 + next.Length);
        next.CopyTo(bytes, 96);
        File.WriteAllBytes(file, bytes);

        var error = Assert.Throws<UserException>(() => HeaderPage.Read(file));
        Assert.Contains("split over several files", error.Message);
        Assert.Contains("gbak", error.Advice);
    }

    [Fact]
    public async Task What_is_newer_than_FireUpdater_is_said_to_be()
    {
        await File.WriteAllBytesAsync(_folder.File("new.fbk"), [0, 2, 4, 12, 0, 0, 0, 1, 2, 3], TestFolder.Cancel);
        var file = _folder.Fixture("fb20-clean");
        var bytes = await File.ReadAllBytesAsync(file, TestFolder.Cancel);
        bytes[18] = 14;
        await File.WriteAllBytesAsync(file, bytes, TestFolder.Cancel);

        foreach (var name in new[] { "new.fbk", "fb20-clean.fdb" })
        {
            var (code, output) = await Run("upgrade", name);
            Assert.Equal(ExitCodes.Failed, code);
            Assert.Contains("was made by a Firebird newer than 5.0", output);
            Assert.Contains("Look for a newer FireUpdater.", output);
        }
        // And no way back to an older one.
        await _folder.Sql("5.0", _folder.File("FIVE.FDB"), "create table t (id integer);", create: "");
        var (back, words) = await Run("upgrade", "FIVE.FDB", "--to", "3.0");
        Assert.Equal(ExitCodes.Failed, back);
        Assert.Contains("already Firebird 5.0", words);
        Assert.Contains("does not go back to an older version", words);
        Assert.Equal(["FIVE.FDB", "fb20-clean.fdb", "new.fbk"], _folder.Contents);
    }

    [Fact]
    public async Task Without_a_report_the_screen_shows_everything()
    {
        await _folder.Sql("2.5", _folder.File("s.fdb"), string.Concat(Enumerable.Range(1, 12).Select(i => $"create table ext{i} external file 'C:\\x{i}.txt' (a char(5));\n")), create: "");

        var (code, output) = await Run("check", "s.fdb");

        Assert.Equal(ExitCodes.Done, code);
        Assert.Contains("EXT12", output);
        Assert.All(Enumerable.Range(1, 12), i => Assert.Contains($"EXT{i}: C:\\x{i}.txt", output, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("listed in the report", output);
    }

    /// <summary>A working copy whose mark is wrong could be written to, by a trigger or a shadow, and nothing else would show it.</summary>
    [Theory]
    [InlineData("2.5", 1), InlineData("2.5", 3), InlineData("3.0", 1), InlineData("3.0", 3), InlineData("4.0", 3), InlineData("5.0", 1), InlineData("5.0", 3)]
    public async Task The_header_is_read_and_marked_as_the_engine_does(string engine, int dialect)
    {
        var file = _folder.File("source.fdb");
        await _folder.Sql(engine, file, "create table t (id integer);", create: "", dialect: dialect);
        var made = HeaderPage.Read(file);
        Assert.Equal((engine, dialect, false), (made.Version, made.Dialect, made.ReadOnly));

        HeaderPage.MakeCopyReadOnly(file, made.OdsMajor);

        Assert.True(HeaderPage.Read(file).ReadOnly);
        await File.WriteAllTextAsync(_folder.File("write.sql"), "insert into t values (1);\n", TestFolder.Cancel);
        var refused = await Tool.Run(new Engine(engine), "isql", ["-q", "-bail", "-i", "write.sql", file], _folder.Path, "SYSDBA", null, null, TestFolder.Cancel);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains(refused.Output, line => line.Contains("read-only database"));
        // And as the engine itself marks it.
        HeaderPage.MakeCopyWritable(file, made.OdsMajor);
        Assert.Equal(0, (await Tool.Run(new Engine(engine), "gfix", ["-mode", "read_only", file], _folder.Path, "SYSDBA", null, null, TestFolder.Cancel)).ExitCode);
        Assert.True(HeaderPage.Read(file).ReadOnly);
    }

    [Fact]
    public void A_database_of_2_1_is_called_that() => Assert.Equal("2.1", HeaderPage.Read(_folder.Fixture("fb21-clean")).Version);

    [Fact]
    public async Task An_encrypted_database_is_refused()
    {
        var encrypted = _folder.File("encrypted.fdb");
        await _folder.Sql("3.0", encrypted, "create table t (id integer);", create: "");
        var bytes = await File.ReadAllBytesAsync(encrypted, TestFolder.Cancel);
        // Encrypted, or on the way there.
        foreach (var flag in new byte[] { 0x40, 0x04 })
        {
            var marked = bytes.ToArray();
            marked[42] |= flag;
            await File.WriteAllBytesAsync(encrypted, marked, TestFolder.Cancel);
            Assert.Contains("encrypted", Assert.Throws<UserException>(() => HeaderPage.Read(encrypted)).Message);
        }
    }

    [Fact]
    public async Task A_database_left_in_shutdown_can_be_upgraded()
    {
        var file = _folder.Fixture("fb20-clean");
        var bytes = await File.ReadAllBytesAsync(file, TestFolder.Cancel);
        bytes[43] |= 0x10; // full shutdown
        bytes[42] |= 0x80;
        await File.WriteAllBytesAsync(file, bytes, TestFolder.Cancel);

        var result = await _folder.Upgrade(_folder.Options(file));
        Assert.True(result.Verified, UpgradeTests.Describe(result));
    }

    [Fact]
    public void Names_in_a_report_cannot_run_as_code()
    {
        var result = new UpgradeResult { Source = new Location(null, @"C:\x.fdb"), Target = "5.0", Output = new Location(null, _folder.File("r.fdb")) };
        result.Problems.Add(new Problem(ProblemKind.Attention, "<script>alert(1)</script>", ["<img src=x onerror=alert(2)>"], "a & b"));
        result.TableRows.Add(new TableRows("<b>T</b>", 1, true));

        var page = File.ReadAllText(Report.Write(result));

        Assert.DoesNotContain("<script", page);
        Assert.DoesNotContain("<img", page);
        Assert.DoesNotContain("<b>", page);
    }

    [Theory]
    [InlineData(@"C:\data\x.fdb", null, @"C:\data\x.fdb")]
    [InlineData(@"srv:C:\data\x.fdb", "srv", @"C:\data\x.fdb")]
    [InlineData("srv/3051:/data/x.fdb", "srv/3051", "/data/x.fdb")]
    [InlineData("srv:alias", "srv", "alias")]
    [InlineData("inet://srv:3051/C:/x.fdb", "srv/3051", "C:/x.fdb")]
    [InlineData("[::1]/3051:alias", "[::1]/3051", "alias")]
    [InlineData(@"\\?\C:\data\x.fdb", null, @"C:\data\x.fdb")]
    [InlineData(@"\\?\UNC\srv\share\x.fdb", null, @"\\srv\share\x.fdb")]
    public void Locations_are_understood(string text, string? host, string path) => Assert.Equal(new Location(host, path), Location.Parse(text));

    [Theory]
    [InlineData("\"C:\\my data\\x.fdb\""), InlineData("& 'C:\\my data\\x.fdb'"), InlineData(" C:\\my data\\x.fdb ")]
    public void A_dragged_file_is_understood(string text) => Assert.Equal(@"C:\my data\x.fdb", GuidedScreen.Clean(text));

    /// <summary>Scripts read it. Something may be added here, but nothing changed or taken away.</summary>
    [Fact]
    public void The_json_report_keeps_its_form()
    {
        var problems = Enum.GetValues<ProblemKind>().Select(kind => new Problem(kind, "title", ["item"], "advice") { Question = kind == ProblemKind.NeedsAnswer ? new CharsetQuestion(false, "WIN1252", [new MalformedText("T.C", [0xF1], true)]) : null }).ToList();
        var result = new UpgradeResult
        {
            Source = Location.Parse("C:\\a.fdb"), Target = "5.0", Output = Location.Parse("C:\\a.fb50.fdb"), Verified = true, SourceVersion = "2.5", Problems = problems, Repairs = ["repair"],
            Differences = [new Difference(Severity.Error, "what", "detail"), new Difference(Severity.Warning, "what", "detail"), new Difference(Severity.Note, "what", "detail")], TableRows = [new TableRows("T", 1, true)],
        };

        var report = JsonSerializer.SerializeToElement(Reporting.Report.Content(result), Reporting.Report.Json);

        Assert.Equal("""
            differences.detail:String, differences.severity:String, differences.what:String, estimatedSecondsLeft:Number, output:String, problems.advice:String, problems.items:String, problems.kind:String, problems.question.option:String,
            problems.question.previews.WIN1252:String, problems.question.suggestion:String, problems.question:Null, problems.title:String, repairs:String, rows:Number, seconds:Number, source:String, sourceVersion:String, started:String,
            tableRows.identical:True, tableRows.name:String, tableRows.rows:Number, tables:Number, target:String, verified:True
            """.ReplaceLineEndings(" "), string.Join(", ", Paths(report, "").Where(path => !path.Contains(".previews.") || path.Contains("WIN1252")).Distinct().Order(StringComparer.Ordinal)));
        Assert.Equal(["blocks", "needsAnswer", "automatic", "attention"], report.GetProperty("problems").EnumerateArray().Select(problem => problem.GetProperty("kind").GetString()));
        Assert.Equal(["error", "warning", "note"], report.GetProperty("differences").EnumerateArray().Select(difference => difference.GetProperty("severity").GetString()));

        static IEnumerable<string> Paths(JsonElement element, string path) => element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Paths(property.Value, path == "" ? property.Name : $"{path}.{property.Name}")),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(item => Paths(item, path)),
            _ => [$"{path}:{element.ValueKind}"],
        };
    }
}
