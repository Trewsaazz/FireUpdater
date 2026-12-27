using FireUpdater.Terminal;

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

    [Theory]
    [InlineData("2.5", true), InlineData("3.0", true), InlineData("4.0", true), InlineData("2.5", false), InlineData("3.0", false), InlineData("4.0", false)]
    public async Task A_database_split_over_several_files_becomes_one(string engine, bool isFull)
    {
        Directory.CreateDirectory(_folder.File("original"));
        string Original(string name) => _folder.File(Path.Combine("original", name));
        await _folder.Sql(engine, Original("a.fdb"), $"""
            create table t (id integer not null primary key, v varchar(1000));
            set term ^;
            execute block as declare i integer = 0; begin while (i < {(isFull ? 1500 : 3)}) do begin insert into t values (:i, rpad('', 1000, 'x' || :i)); i = i + 1; end end^
            set term ;^
            """, create: $"page_size 4096 length 300 pages file '{Original("a.2")}' starting at page 301 length 100 pages file '{Original("a.3")}'");
        // A copy in another folder still names the files of the original, which can have changed since.
        string[] files = ["a.fdb", "a.2", "a.3"];
        foreach (var name in files) File.Copy(Original(name), _folder.File(name));
        foreach (var name in files[1..]) File.WriteAllText(Original(name), "changed");
        var before = files.Select(name => TestFolder.Hash(_folder.File(name))).ToList();

        var result = await _folder.Upgrade(_folder.Options(_folder.File("a.fdb")));

        Assert.True(result.Verified, Describe(result));
        Assert.Equal(isFull ? 1500 : 3, result.Rows);
        Assert.Equal(3, Assert.Single(result.Problems, problem => problem.Title.Contains("split over 3 files")).Items.Count);
        Assert.Equal(before, files.Select(name => TestFolder.Hash(_folder.File(name))));
        Assert.Equal("0", await _folder.Value("5.0", result.Output!.Path, "select count(*) from rdb$files"));
        Assert.DoesNotContain(await Verifier.Run(Location.Parse(_folder.File("a.fdb")), result.Output!, _folder.Options(_folder.File("a.fdb")), _folder, TestFolder.Cancel), difference => difference.Severity == Severity.Error);

        Assert.Contains("is part 2", Assert.Throws<UserException>(() => HeaderPage.Read(_folder.File("a.2"))).Message);
        if (isFull)
        {
            using (var cut = new FileStream(_folder.File("a.fdb"), FileMode.Open)) cut.SetLength(cut.Length - 4096);
            Assert.Contains("shorter", (await Assert.ThrowsAsync<UserException>(() => _folder.Check(_folder.Options(_folder.File("a.fdb"))))).Message);
        }
        File.Copy(_folder.File("a.3"), _folder.File("a.2"), overwrite: true);
        Assert.Contains("is not part 2", (await Assert.ThrowsAsync<UserException>(() => _folder.Check(_folder.Options(_folder.File("a.fdb"))))).Message);
        File.Delete(_folder.File("a.2"));
        File.Delete(Original("a.2"));
        Assert.Contains("part 2 of a.fdb, is not there", (await Assert.ThrowsAsync<UserException>(() => _folder.Check(_folder.Options(_folder.File("a.fdb"))))).Message);
    }

    [Theory]
    [InlineData("2.5", "3.0"), InlineData("2.5", "5.0"), InlineData("3.0", "4.0"), InlineData("4.0", "5.0")]
    public async Task What_needs_each_other_and_odd_names_arrive(string engine, string target)
    {
        var source = _folder.File("entangled.fdb");
        await _folder.Sql(engine, source, SampleDatabases.Entangled(source), create: "default character set utf8");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, Describe(result));
        // The procedures that call each other work, and Ann has what Joe gave her.
        Assert.Equal(["0", "2", "8", "2"], await _folder.Values(target, result.Output!.Path, ["select x from p1(4)", "select count(*) from a", "execute block returns (x integer) as begin execute procedure p_self(3) returning_values x; suspend; end",
            "select count(distinct rdb$relation_name) from rdb$user_privileges where rdb$user = 'ANN' and rdb$grantor = 'JOE'"]));
    }

    [Fact]
    public async Task Runs_at_the_same_time_do_not_get_in_each_others_way()
    {
        var source = _folder.Fixture("fb20-reserved");
        var hash = TestFolder.Hash(source);
        // The program itself is a process for each run, so each gets its own view here too.
        async Task<object> Run(string output)
        {
            try { return await new Upgrader(_folder.Options(source) with { Output = new Location(null, _folder.File(output)) }, new JsonView()).Upgrade(TestFolder.Cancel); }
            catch (UserException error) { return error; }
        }

        var results = await Task.WhenAll(Run("same.fdb"), Run("same.fdb"), Run("same.fdb"), Run("other.fdb"));

        Assert.True(Assert.IsType<UpgradeResult>(results[3]).Verified);
        Assert.True(Assert.Single(results[..3].OfType<UpgradeResult>()).Verified);
        Assert.All(results[..3].OfType<UserException>(), error => Assert.Contains("already exists", error.Message));
        Assert.Equal(["fb20-reserved.fdb", "other.fdb", "same.fdb"], _folder.Contents);
        Assert.Equal(hash, TestFolder.Hash(source));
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
    [InlineData("Copy"), InlineData("Read"), InlineData("Check"), InlineData("Convert"), InlineData("Repair"), InlineData("Verify")]
    public async Task Cancelling_leaves_nothing_behind(string step)
    {
        var source = _folder.Fixture("fb21-employee");
        var before = TestFolder.Hash(source);
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Upgrader(_folder.Options(source), new CancelAt(step, cancel)).Upgrade(cancel.Token));

        Assert.Equal(["fb21-employee.fdb"], _folder.Contents);
        Assert.Equal(before, TestFolder.Hash(source));
    }

    [Theory]
    [InlineData(1), InlineData(3), InlineData(1 << 20)]
    public async Task Calls_in_a_backup_are_found_wherever_the_pieces_end(int piece)
    {
        byte[] call = [100, 3, (byte)'S', (byte)'I', (byte)'N', 1], almost = [100, 3, (byte)'S', (byte)'I', (byte)'N', 2];
        byte[] backup = [.. call, 7, .. almost, .. call, .. call, 100, 3];
        var function = new ExternalFunction("SIN", "ib_udf", "IB_UDF_sin", []) { Arguments = [new(0, 27, 8, 0, null, 1), new(1, 27, 8, 0, null, 1)] };
        using var result = new MemoryStream();

        await LegacyFunctions.CallBuiltIns(new Pieces(backup, piece), result, [function]);

        call[0] = 186;
        Assert.Equal([.. call, 7, .. almost, .. call, .. call, 100, 3], result.ToArray());
    }

    [Theory]
    [InlineData("fb20-clean"), InlineData("fb20-dialect1"), InlineData("fb21-employee")]
    public async Task Two_steps_give_the_same_as_one(string fixture)
    {
        var source = _folder.Fixture(fixture);
        var first = await _folder.Upgrade(_folder.Options(source, "3.0") with { Output = new Location(null, _folder.File("first.fdb")) });
        var second = await _folder.Upgrade(_folder.Options(first.Output!.Path) with { Output = new Location(null, _folder.File("second.fdb")) });
        var direct = await _folder.Upgrade(_folder.Options(source) with { Output = new Location(null, _folder.File("direct.fdb")) });
        Assert.True(first.Verified && second.Verified && direct.Verified);

        var differences = await Verifier.Run(second.Output!, direct.Output!, _folder.Options(source), _folder, TestFolder.Cancel);

        Assert.DoesNotContain(differences, difference => difference.Severity == Severity.Error);
    }

    /// <summary>Gives only so much at a time, as a pipe does.</summary>
    private sealed class Pieces(byte[] content, int size) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }

    internal sealed class CancelAt(string step, CancellationTokenSource cancel) : IProgressView
    {
        public void Begin(string name) { if (name == step) cancel.CancelAfter(20); }
        public void Detail(string text, double done) { }
        // A step can finish before the timer fires; it still has to stop before the next one ends.
        public void End(string summary) { if (cancel.IsCancellationRequested) return; }
    }

    internal static string Describe(UpgradeResult result) => string.Join("\n",
        result.Problems.Select(problem => $"{problem.Kind}: {problem.Title}: {string.Join("; ", problem.Items)}").Concat(result.Differences.Where(difference => difference.Severity == Severity.Error).Select(difference => $"{difference.What} {difference.Detail}")));
}
