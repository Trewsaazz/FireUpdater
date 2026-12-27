using System.Text.Json;
using FireUpdater.Terminal;

namespace FireUpdater.Tests;

/// <summary>Whole folders, with a person at the keyboard and without.</summary>
public sealed class FolderTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Every_question_comes_before_the_work()
    {
        _folder.Fixture("fb20-charset", "a.fdb");
        _folder.Fixture("fb20-clean", "b.fdb");
        _folder.Fixture("fb20-nulls", "c.fdb");
        var asked = 0;

        var code = await Run(question => { asked++; Assert.Empty(Results); return "WIN1252"; }, (count, time) =>
        {
            Assert.Equal(2, count);
            Assert.True(time > TimeSpan.Zero);
            Assert.Empty(Results);
            return true;
        });

        Assert.Equal(ExitCodes.NeedsDecision, code); // c.fdb has empty values in its key
        Assert.True(asked > 0);
        Assert.Equal(["a.fb50.fdb", "b.fb50.fdb"], Results);
        var page = await File.ReadAllTextAsync(_folder.File("fireupdater.report.html"), TestFolder.Cancel);
        Assert.Contains("a.fb50.report.html", page);
        Assert.Contains("needs you first", page);
    }

    [Fact]
    public async Task Databases_that_differ_only_in_their_extension_each_get_a_result()
    {
        // The first was upgraded before the others came.
        _folder.Fixture("fb20-clean", "sales.gdb");
        Assert.Equal(ExitCodes.Done, await Run(_ => null, (_, _) => true));
        Assert.Equal(["sales.fb50.fdb"], Results);
        _folder.Fixture("fb21-clean", "sales.fdb");
        _folder.Fixture("fb20-udf", "sales.ib");

        Assert.Equal(ExitCodes.Done, await Run(_ => null, (_, _) => true));

        Assert.Equal(["sales.fb50.fdb", "sales.fdb.fb50.fdb", "sales.ib.fb50.fdb"], Results);
        // All are done now, and no result is taken for another database.
        var before = _folder.Contents.ToList();
        Assert.Equal(ExitCodes.Done, await Run(_ => null, (_, _) => true));
        Assert.Equal(before, _folder.Contents);
        Assert.Equal(["sales.fdb", "sales.gdb", "sales.ib"], FolderRun.Find(_folder.Path, ".fb40").Select(Path.GetFileName));
    }

    [Fact]
    public async Task Saying_no_creates_nothing()
    {
        _folder.Fixture("fb20-clean", "b.fdb");
        Assert.Equal(ExitCodes.Done, await Run(_ => null, (_, _) => false));
        Assert.Equal(["b.fdb"], _folder.Contents);
    }

    [Fact]
    public async Task A_question_nobody_answers_leaves_the_others_alone()
    {
        _folder.Fixture("fb20-charset", "a.fdb");
        _folder.Fixture("fb20-clean", "b.fdb");
        Assert.Equal(ExitCodes.NeedsDecision, await Run(_ => null, (count, _) => count == 1));
        Assert.Equal(["b.fb50.fdb"], Results);
    }

    private IEnumerable<string> Results => _folder.Contents.Where(name => name.EndsWith(".fb50.fdb", StringComparison.Ordinal));

    private Task<int> Run(Func<CharsetQuestion, string?> ask, Func<int, TimeSpan, bool> confirm) =>
        FolderRun.Run([_folder.Path], null, _folder.Options(_folder.Path), checkOnly: false, _folder, TestFolder.Cancel, ask, confirm);

    [Fact]
    public void Databases_are_found_by_their_content()
    {
        _folder.Fixture("fb20-clean", "data.bin");
        _folder.Fixture("fb15-old", "old");
        File.WriteAllBytes(_folder.File("picture.png"), new byte[4096]);
        File.WriteAllText(_folder.File("short"), "x");
        var busy = _folder.Fixture("fb21-clean", "busy.dat");
        using var open = new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite); // as a server has it

        Assert.Equal(["busy.dat", "data.bin", "old"], FolderRun.Find(_folder.Path, ".fb50").Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(2, 0.5, ""), InlineData(60, 0.001, ""), InlineData(60, 0.5, ", 60 s left"), InlineData(600, 0.25, ", 30 min left"), InlineData(36000, 0.5, ", 10 h 0 min left")]
    public void Time_left_is_told_when_it_can_be_known(double elapsed, double done, string expected) => Assert.Equal(expected, ConsoleView.Left(TimeSpan.FromSeconds(elapsed), done));
}
