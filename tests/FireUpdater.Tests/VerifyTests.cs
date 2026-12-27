namespace FireUpdater.Tests;

/// <summary>The comparison is only worth something if it notices the smallest change.</summary>
public sealed class VerifyTests : IClassFixture<VerifyTests.Pair>, IDisposable
{
    private const string Setup = """
        create table t (id integer not null primary key, name varchar(20), name2 varchar(20), amount double precision, note blob sub_type text, born timestamp);
        create generator g; set generator g to 41;
        create index ix_name on t (name);
        grant select on t to public;
        comment on table t is 'the table';
        set term ^; create procedure p returns (x integer) as begin x = 1; suspend; end^ set term ;^
        insert into t values (1, 'one', 'two', 0.1, 'long text', '2001-02-03 04:05:06.7891');
        insert into t values (2, '', '', 0, '', null);
        insert into t values (3, 'one', null, 0.1, null, null);
        insert into t values (20, 'a' || ascii_char(1) || 'b', 'c', 0, null, null);
        """;

    /// <summary>One upgraded pair; every test changes its own copy.</summary>
    public sealed class Pair : IAsyncLifetime
    {
        internal TestFolder Folder { get; } = new();

        public async ValueTask InitializeAsync()
        {
            await Folder.Sql("2.5", Folder.File("before.fdb"), Setup, create: "");
            var result = await Folder.Upgrade(Folder.Options(Folder.File("before.fdb")) with { Output = new Location(null, Folder.File("after.fdb")) });
            Assert.True(result.Verified, UpgradeTests.Describe(result));
        }

        public ValueTask DisposeAsync()
        {
            Folder.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private readonly TestFolder _folder = new();
    private readonly Pair _pair;

    public VerifyTests(Pair pair) => _pair = pair;

    public void Dispose() => _folder.Dispose();

    /// <summary>A large table is shared between readers. Together they have to find what one finds alone.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0"), InlineData("5.0")]
    public async Task Several_readers_of_one_table_find_what_one_finds(string engine)
    {
        var file = _folder.File("large.fdb");
        var noise = string.Join(" || ", Enumerable.Repeat("uuid_to_char(gen_uuid())", 9));
        await _folder.Sql(engine, file, $"""
            create table t (id integer not null primary key, noise varchar(400), old varchar(10), note blob, twice computed by (id * 2));
            create table small (id integer);
            set term ^;
            execute block as declare i integer = 0; begin
                while (i < 16000) do begin i = i + 1; insert into t values (:i, {noise}, ascii_char(iif(mod(:i, 3) = 0, 233, 101)), :i); end
                insert into small values (1);
            end^
            set term ;^
            commit;
            {(engine == "2.5" ? "alter table t add missing varchar(5) not null;" : "") /* later ones refuse this */}
            """, create: "page_size 4096");
        Assert.NotEqual("1", await _folder.Value(engine, file, "select count(*) from rdb$pages p join rdb$relations r on r.rdb$relation_id = p.rdb$relation_id where r.rdb$relation_name = 'T' and p.rdb$page_type = 4"));
        Task<Fingerprint> Read(int threads) => WorkerProcess.Run<Fingerprint>(new WorkerRequest(WorkerTask.Fingerprint, engine, file) { Threads = threads, PerColumn = true }, _folder.Path, null, TestFolder.Cancel);

        var (alone, together) = (await Read(1), await Read(6));

        Assert.Equal(["SMALL", "T"], together.Tables.Select(table => table.Name));
        var (one, many) = (alone.Tables[1], together.Tables[1]);
        Assert.Equal((16000, one.Hash), (many.Rows, many.Hash));
        Assert.Equal(one.ColumnHashes!, many.ColumnHashes!);
        Assert.Equal(5333, many.UndeclaredText["OLD"]);
        Assert.Equal(engine == "2.5" ? 16000 : 0, many.ForbiddenNulls.GetValueOrDefault("MISSING"));
        Assert.Equal(one.WrongRows.Select(rows => (rows.Key, rows.Value.Count)), many.WrongRows.Select(rows => (rows.Key, rows.Value.Distinct().Count())));
        Assert.Equal((alone.Computed[0].Hash, 16000), (Assert.Single(together.Computed).Hash, together.Computed[0].Rows));

        // A page of rows in the middle: the shares of the readers that were done before must not pass for the table.
        var bytes = await File.ReadAllBytesAsync(file, TestFolder.Cancel);
        const int dataPage = 5;
        var page = Enumerable.Range(bytes.Length / 4096 / 2, 100).First(number => bytes[number * 4096] == dataPage);
        bytes.AsSpan(page * 4096, 4096).Fill(0xEE);
        await File.WriteAllBytesAsync(file, bytes, TestFolder.Cancel);
        var damaged = await Read(6);
        Assert.Equal("T", Assert.Single(damaged.UnreadableTables).Key);
        Assert.Equal("SMALL", Assert.Single(damaged.Tables).Name);
    }

    private async Task<List<Difference>> CompareAfter(string change)
    {
        File.Copy(_pair.Folder.File("after.fdb"), _folder.File("after.fdb"));
        if (change != "") await _folder.Sql("5.0", _folder.File("after.fdb"), change);
        var (before, after) = (Location.Parse(_pair.Folder.File("before.fdb")), Location.Parse(_folder.File("after.fdb")));
        return await Verifier.Run(before, after, new UpgradeOptions(before, Engine.V50), _folder, TestFolder.Cancel);
    }

    [Fact]
    public async Task An_untouched_result_is_identical() =>
        Assert.DoesNotContain(await CompareAfter(""), difference => difference.Severity == Severity.Error);

    [Theory]
    [InlineData("update t set name = 'onE' where id = 1;", "Table T")]
    [InlineData("update t set name = 'one ' where id = 1;", "Table T")]
    [InlineData("update t set name = null where id = 2;", "Table T")]
    [InlineData("update t set name = 'on', name2 = 'etwo' where id = 1;", "Table T")]
    [InlineData("update t set name = 'a', name2 = 'b' || ascii_char(1) || 'c' where id = 20;", "Table T")] // the same bytes, also with a mark between the two
    [InlineData("update t set note = null where id = 2;", "Table T")]
    [InlineData("update t set note = 'long texT' where id = 1;", "Table T")]
    [InlineData("update t set amount = 0.10000000000000002 where id = 1;", "Table T")]
    [InlineData("update t set born = '2001-02-03 04:05:06.7892' where id = 1;", "Table T")]
    [InlineData("update t set id = 4 where id = 3;", "Table T")]
    [InlineData("delete from t where id = 3;", "Table T")]
    [InlineData("insert into t (id) values (9);", "Table T")]
    [InlineData("set generator g to 42;", "Generator G")]
    [InlineData("revoke select on t from public;", "Permission")]
    [InlineData("grant insert on t to joe;", "Permission")]
    [InlineData("drop index ix_name;", "Index")]
    [InlineData("alter index ix_name inactive;", "Index")]
    [InlineData("comment on table t is 'a table';", "Table T")]
    [InlineData("alter table t add extra integer;", "Column T.EXTRA")]
    [InlineData("drop procedure p;", "Procedure P")]
    [InlineData("set term ^; alter procedure p returns (x integer) as begin x = 2; suspend; end^ set term ;^", "Procedure P")]
    [InlineData("create table more (id integer);", "MORE")]
    [InlineData("comment on column t.born is '0';", "Column T.BORN")]
    [InlineData("create trigger tr for t before insert as begin end;", "Trigger TR")]
    [InlineData("create exception e 'x';", "Exception E")]
    [InlineData("create role r;", "Role R")]
    [InlineData("create domain d as integer;", "Domain D")]
    [InlineData("create view v as select id from t;", "V")]
    [InlineData("alter table t add constraint c check (id > 0);", "Constraint C")]
    [InlineData("alter table t alter id position 2;", "Column T.ID")]
    public async Task One_small_change_is_noticed(string change, string where)
    {
        var differences = await CompareAfter(change);

        Assert.Contains(differences, difference => difference.Severity == Severity.Error && difference.What.Contains(where));
    }
}
