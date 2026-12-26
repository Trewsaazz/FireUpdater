namespace FireUpdater.Tests;

/// <summary>The comparison is only worth something if it notices the smallest change.</summary>
public sealed class VerifyTests : IClassFixture<VerifyTests.Pair>, IDisposable
{
    private const string Setup = """
        create table t (id integer not null primary key, name varchar(20), amount double precision, note blob sub_type text, born timestamp);
        create generator g; set generator g to 41;
        create index ix_name on t (name);
        grant select on t to public;
        comment on table t is 'the table';
        set term ^; create procedure p returns (x integer) as begin x = 1; suspend; end^ set term ;^
        insert into t values (1, 'one', 0.1, 'long text', '2001-02-03 04:05:06.7891');
        insert into t values (2, '', 0, '', null);
        insert into t values (3, 'one', 0.1, null, null);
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
