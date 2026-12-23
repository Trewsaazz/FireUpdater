namespace FireUpdater.Tests;

public sealed class UpgradeTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task The_owner_stays_the_owner()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table t (id integer not null primary key); insert into t values (1);", user: "MARIA", create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, Describe(result));
        Assert.Equal("MARIA", await _folder.Value("5.0", result.Output!.Path, "select mon$owner from mon$database"));
    }

    [Fact]
    public async Task A_read_only_database_stays_read_only()
    {
        var source = _folder.Fixture("fb20-clean");
        HeaderPage.MakeCopyReadOnly(source, 11);

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, Describe(result));
        Assert.True(HeaderPage.Read(result.Output!.Path).ReadOnly);
    }

    [Fact]
    public async Task An_existing_result_is_never_replaced()
    {
        var source = _folder.Fixture("fb20-clean");
        await File.WriteAllTextAsync(_folder.File("fb20-clean.fb50.fdb"), "mine", TestFolder.Cancel);

        await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(_folder.Options(source)));

        Assert.Equal("mine", await File.ReadAllTextAsync(_folder.File("fb20-clean.fb50.fdb"), TestFolder.Cancel));
    }

    [Fact]
    public async Task A_file_in_use_is_refused()
    {
        var source = _folder.Fixture("fb20-clean");
        await using var user = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(_folder.Options(source)));

        Assert.Contains("in use", error.Message);
    }

    [Theory]
    [InlineData("Copy"), InlineData("Read"), InlineData("Check"), InlineData("Back up"), InlineData("Restore"), InlineData("Repair"), InlineData("Verify")]
    public async Task Cancelling_leaves_nothing_behind(string step)
    {
        var source = _folder.Fixture("fb21-employee");
        var before = TestFolder.Hash(source);
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Upgrader(_folder.Options(source), new CancelAt(step, cancel)).Upgrade(cancel.Token));

        Assert.Equal(["fb21-employee.fdb"], _folder.Contents);
        Assert.Equal(before, TestFolder.Hash(source));
    }

    internal sealed class CancelAt(string step, CancellationTokenSource cancel) : IProgressView
    {
        public void Begin(string name) { if (name == step) cancel.CancelAfter(20); }
        public void Detail(string text) { }
        // A step can finish before the timer fires; it still has to stop before the next one ends.
        public void End(string summary) { if (cancel.IsCancellationRequested) return; }
    }

    internal static string Describe(UpgradeResult result) => string.Join("\n",
        result.Problems.Select(problem => $"{problem.Kind}: {problem.Title}: {string.Join("; ", problem.Items)}").Concat(result.Differences.Where(difference => difference.Severity == Severity.Error).Select(difference => $"{difference.What} {difference.Detail}")));
}
