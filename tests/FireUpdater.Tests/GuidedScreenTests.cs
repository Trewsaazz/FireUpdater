namespace FireUpdater.Tests;

/// <summary>The questions a person answers, from start to end, in a real console.</summary>
public sealed class GuidedScreenTests : IDisposable
{
    private const string Down = PseudoTerminal.Down, Enter = PseudoTerminal.Enter;

    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private PseudoTerminal Open(int columns = 120, params string[] dropped) => new(_folder.Path, dropped, columns);

    [Theory]
    [InlineData(40), InlineData(80), InlineData(200)]
    public async Task A_file(int columns)
    {
        var source = _folder.Fixture("fb20-clean", "my sales.fdb");
        var hash = TestFolder.Hash(source);
        using var screen = Open(columns);

        await screen.Answer("What do you want to upgrade?", Enter);
        await screen.Answer("type its path:", _folder.File("nothing.fdb") + Enter);
        await screen.Answer("There is no file", $"\"{source}\"{Enter}"); // as a file dragged into the window arrives
        await screen.Answer("Upgrade to which version?", Down + Enter);
        await screen.Answer("Where should the new database go?", Enter);
        await screen.Answer("Upgrade to Firebird 4.0 now?", Enter);
        await screen.See("identical");
        Assert.Equal(ExitCodes.Done, await screen.Close());

        Assert.Equal(hash, TestFolder.Hash(source));
        Assert.Contains("my sales.fb40.fdb", _folder.Contents);
        Assert.DoesNotContain(_folder.Contents, name => name.StartsWith("fireupdater-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dropped_file_with_its_places_and_character_set()
    {
        var source = _folder.Fixture("fb20-charset", "in.fdb");
        Directory.CreateDirectory(_folder.File("new ones"));
        Directory.CreateDirectory(_folder.File("temporary"));
        using var screen = Open(120, source);

        await screen.Answer("Upgrade to which version?", Enter);
        await screen.Answer("Where should the new database go?", Down + Down + Down + Enter);
        await screen.Answer("type its path:", _folder.File("missing") + Enter);
        await screen.Answer("There is no such folder.", _folder.File("temporary") + Enter);
        await screen.Answer("Where should the new database go?", Down + Enter);
        await screen.Answer("type its path:", _folder.File("new ones") + Enter);
        await screen.Answer("I do not know, stop here", Enter); // the first line is the suggestion
        await screen.Answer("Upgrade to Firebird 5.0 now?", Enter);
        Assert.Equal(ExitCodes.Done, await screen.Close());

        Assert.True(File.Exists(_folder.File("new ones/in.fb50.fdb")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder.File("temporary")));
        Assert.Equal(["in.fdb", "new ones", "temporary"], _folder.Contents);
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task Columns_that_need_a_missing_library(bool goesOn)
    {
        var source = _folder.File("in.fdb");
        await _folder.Sql("2.5", source, """
            declare external function size_of cstring(200) returns integer by value entry_point 'IB_UDF_strlen' module_name 'ib_udf';
            create table t (id integer not null primary key, n computed by (size_of(id))); insert into t (id) values (1); commit;
            alter external function size_of module_name 'vendor';
            """, create: "");
        using var screen = Open(120, source);

        await screen.Answer("Upgrade to which version?", Enter);
        await screen.Answer("Where should the new database go?", Enter);
        await screen.Answer("Go on with these columns empty?", goesOn ? Enter : Down + Enter);
        if (goesOn)
        {
            await screen.Answer("Upgrade to Firebird 5.0 now?", Enter);
            await screen.See("identical");
        }
        else await screen.See("Nothing was changed or created.");
        Assert.Equal(goesOn ? ExitCodes.Done : ExitCodes.NeedsDecision, await screen.Close());

        Assert.Equal(goesOn, File.Exists(_folder.File("in.fb50.fdb")));
    }

    [Fact]
    public async Task Text_from_two_systems()
    {
        var source = _folder.File("in.fdb");
        await _folder.Sql("2.5", source, "create table t (a varchar(20) character set utf8, b varchar(20) character set utf8); insert into t values ('ESPANAXY', 'OTHERXY');", create: "");
        ProblemTests.Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");
        ProblemTests.Patch(source, "OTHERXY"u8, "OTH\u00A4RXY");
        using var screen = Open(120, source);

        await screen.Answer("Upgrade to which version?", Enter);
        await screen.Answer("Where should the new database go?", Enter);
        await screen.Answer("Did it all come from the same programs?", Down + Enter);
        await screen.Answer("I do not know, stop here", Enter); // T.A: the first line is WIN1252
        await screen.Answer("T.B", "");
        await screen.Answer("Another character set", Down + Down + Down + Down + Down + Enter); // DOS850
        await screen.Answer("Upgrade to Firebird 5.0 now?", Enter);
        Assert.Equal(ExitCodes.Done, await screen.Close());
        Assert.Equal(["ESPAÑAXY", "OTHñRXY"], await _folder.Values("5.0", _folder.File("in.fb50.fdb"), ["select a from t", "select b from t"]));
    }

    [Fact]
    public async Task Saying_no_or_pressing_ctrl_c_leaves_nothing()
    {
        var source = _folder.Fixture("fb20-clean");
        using (var screen = Open(120, source))
        {
            await screen.Answer("Upgrade to which version?", Enter);
            await screen.Answer("Where should the new database go?", Enter);
            await screen.Answer("Upgrade to Firebird 5.0 now?", Down + Enter);
            await screen.See("Nothing was changed or created.");
            Assert.Equal(ExitCodes.Done, await screen.Close());
        }
        using (var screen = Open(120, source)) // at a question
        {
            await screen.Answer("Upgrade to which version?", PseudoTerminal.CtrlC);
            Assert.Equal(ExitCodes.Cancelled, await screen.Exit());
        }
        using (var screen = Open(120, source)) // at work
        {
            await screen.Answer("Upgrade to which version?", Enter);
            await screen.Answer("Where should the new database go?", Enter);
            await screen.Answer("Upgrade to Firebird 5.0 now?", Enter);
            await screen.Answer("Convert", PseudoTerminal.CtrlC);
            Assert.Equal(ExitCodes.Cancelled, await screen.Exit());
        }
        Assert.Equal(["fb20-clean.fdb"], _folder.Contents);
    }

    /// <summary>The window closes with the program when it was opened by a double click.</summary>
    [Fact]
    public async Task The_reason_is_shown_before_the_window_closes()
    {
        await _folder.Sql("5.0", _folder.File("new.fdb"), "create table t (id integer);", create: "");
        using var screen = Open(120, _folder.File("new.fdb"));
        await screen.See("already Firebird 5.0");
        Assert.Equal(ExitCodes.Failed, await screen.Close());
    }

    [Fact]
    public async Task A_folder()
    {
        Directory.CreateDirectory(_folder.File("old"));
        Directory.CreateDirectory(_folder.File("new"));
        _folder.Fixture("fb20-clean", "old/a.fdb");
        _folder.Fixture("fb21-clean", "old/b.fdb");
        using var screen = Open();

        await screen.Answer("What do you want to upgrade?", Down + Down + Enter);
        await screen.Answer("type its path:", _folder.File("old") + Enter);
        await screen.Answer("Upgrade to which version?", Enter);
        await screen.Answer("Where should the new databases go?", Down + Enter);
        await screen.Answer("type its path:", _folder.File("new") + Enter);
        await screen.Answer("2 databases can be upgraded", Enter);
        Assert.Equal(ExitCodes.Done, await screen.Close());

        Assert.True(File.Exists(_folder.File("new/a.fb50.fdb")));
        Assert.True(File.Exists(_folder.File("new/b.fb50.fdb")));
        Assert.Equal(2, Directory.GetFiles(_folder.File("old")).Length);
    }

    [Fact]
    public async Task From_a_server_to_a_server_with_its_users()
    {
        using var old = new PrivateServer("Firebird-2.5.9");
        using var target = new PrivateServer("Firebird-5.0");
        File.Copy(_folder.Fixture("fb20-clean"), old.PathOf("live.fdb"));

        using (var screen = Open())
        {
            await screen.Answer("What do you want to upgrade?", Down + Enter);
            await screen.Answer("Server name", old.Host + Enter);
            await screen.Answer("Path or alias", old.PathOf("live.fdb") + Enter);
            await screen.Answer("User:", Enter);
            await screen.Answer("Password of SYSDBA", PrivateServer.Password + Enter);
            await screen.Answer("Upgrade to which version?", Enter);
            await screen.Answer("Where should the new database go?", Down + Down + Enter);
            await screen.Answer("Server name", target.Host + Enter);
            await screen.Answer("Path or alias", target.PathOf("new.fdb") + Enter);
            await screen.Answer("User:", Enter);
            await screen.Answer("Password of SYSDBA", PrivateServer.Password + Enter);
            await screen.Answer("Upgrade to Firebird 5.0 now?", Enter);
            Assert.Equal(ExitCodes.Done, await screen.Close());
            Assert.True(File.Exists(target.PathOf("new.fdb")));
            Assert.DoesNotContain(PrivateServer.Password, screen.Shown);
        }
        using (var screen = Open())
        {
            await screen.Answer("What do you want to upgrade?", Down + Down + Down + Enter);
            await screen.Answer("type SERVER:PATH", $"{old.Host}:{old.PathOf("live.fdb")}{Enter}");
            await screen.Answer("User:", Enter);
            await screen.Answer("Password of SYSDBA", PrivateServer.Password + Enter);
            Assert.Equal(ExitCodes.Done, await screen.Close());
            Assert.True(File.Exists(_folder.File("users.sql")));
        }
        using (var screen = Open())
        {
            await screen.Answer("What do you want to upgrade?", Down + Down + Down + Down + Enter);
            await screen.Answer("Server name", target.Host + Enter);
            await screen.Answer("Path or alias", target.PathOf("new.fdb") + Enter);
            await screen.Answer("User:", Enter);
            await screen.Answer("Password of SYSDBA", "wrong" + Enter);
            await screen.See("password is wrong");
            Assert.Equal(ExitCodes.Failed, await screen.Close());
        }
    }
}
