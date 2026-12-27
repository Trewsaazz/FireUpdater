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
    [InlineData("grant create table to joe;", "Permission")]
    [InlineData("grant alter any procedure to public;", "Permission")]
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

    /// <summary>One table for each type, so that a type that is not compared cannot hide behind another. All of them are changed at once.</summary>
    [Fact]
    public async Task The_smallest_change_counts_in_every_type_and_every_row()
    {
        const int rows = 501;
        var large = "cast(rpad('', 8000, 'b') as blob sub_type text)" + string.Concat(Enumerable.Repeat(" || rpad('', 8000, 'b')", 9));
        (string Type, string Value, string Changed)[] types =
        [
            ("smallint", "2", "3"), ("integer", "-2", "-1"), ("bigint", "9223372036854775806", "9223372036854775807"), ("int128", "170141183460469231731687303715884105726", "170141183460469231731687303715884105727"),
            ("numeric(4, 2)", "0.02", "0.03"), ("numeric(9, 9)", "0.000000002", "0.000000003"), ("numeric(18, 18)", "0.000000000000000002", "0.000000000000000003"), ("numeric(38, 38)", "'0.00000000000000000000000000000000000002'", "'0.00000000000000000000000000000000000003'"),
            ("float", "1", "1.0000001"), ("double precision", "1e0", "1.0000000000000002e0"), ("double precision", "0e0", "-0e0"), ("double precision", "0e0", "power(2e0, -1074)"),
            ("decfloat(16)", "1.000000000000000", "1.000000000000001"), ("decfloat(34)", "cast('1' as decfloat(34))", "cast('1.0' as decfloat(34))"), ("boolean", "false", "true"), ("boolean", "false", "null"),
            ("date", "date '0001-01-01'", "date '0001-01-02'"), ("time", "time '23:59:59.9998'", "time '23:59:59.9999'"), ("timestamp", "timestamp '9999-12-31 23:59:59.9998'", "timestamp '9999-12-31 23:59:59.9999'"),
            ("time with time zone", "time '12:00:00.0000 UTC'", "time '12:00:00.0001 UTC'"), ("timestamp with time zone", "timestamp '2020-01-01 12:00 Europe/Madrid'", "timestamp '2020-01-01 12:00 Europe/Paris'"),
            ("char(10)", "'b'", "'c'"), ("char(10) character set octets", "x'00'", "x'01'"), ("varchar(10)", "'b'", "'b '"), ("varchar(10)", "''", "null"), ("varchar(10) character set octets", "x'00'", "x'0000'"),
            ("varchar(10) character set win1252", "'Ñ'", "'Ð'"), ("varchar(10) character set utf8", "'é'", "'è'"), ("varchar(8000)", "rpad('', 8000, 'b')", "rpad('', 7999, 'b') || 'c'"),
            ("blob sub_type text", "'b'", "'c'"), ("blob sub_type binary", "x'00'", "x'01'"), ("blob sub_type binary", "''", "null"), ("blob sub_type -7 segment size 80", "cast(x'00' as blob sub_type binary)", "cast(x'01' as blob sub_type binary)"),
            ("blob sub_type text", $"{large} || 'b'", $"{large} || 'c'"),
        ];
        // The long ones are not worth 501 rows each.
        int Rows(string value) => value.Contains("8000") ? 3 : rows;
        await _folder.Sql("4.0", _folder.File("source.fdb"), "set term ^;\n" + string.Concat(types.Select((type, i) =>
            $"create table t{i:00} (id integer not null primary key, v {type.Type})^\ncommit^\nexecute block as declare n integer = 0; begin while (n < {Rows(type.Value)}) do begin n = n + 1; insert into t{i:00} values (:n, {type.Value}); end end^\n"))
            + """
            create table one (a integer, b integer)^ create table two (a integer, b integer)^ commit^
            insert into one values (1, 1)^ insert into one values (1, 1)^ insert into one values (2, 2)^ insert into one values (3, 4)^ insert into two values (5, 5)^ insert into two values (6, 6)^
            set term ;^
            """, create: "default character set utf8");
        var before = Location.Parse(_folder.File("source.fdb"));
        var result = await _folder.Upgrade(_folder.Options(before.Path));
        Assert.True(result.Verified, UpgradeTests.Describe(result));

        async Task<List<string>> Different(string change)
        {
            var copy = _folder.File("changed.fdb");
            File.Copy(result.Output!.Path, copy, overwrite: true);
            await _folder.Sql("5.0", copy, change);
            return [.. (await Verifier.Run(before, Location.Parse(copy), new UpgradeOptions(before, Engine.V50), _folder, TestFolder.Cancel)).Where(difference => difference.Severity == Severity.Error).Select(difference => difference.What).Order()];
        }
        Assert.Empty(await Different(""));
        foreach (var part in new[] { 0, 1, 2 })
            Assert.Equal(types.Select((_, i) => $"Table T{i:00}"), await Different(string.Join("\n", types.Select((type, i) => $"update t{i:00} set v = {type.Changed} where id = {(part == 0 ? 1 : part == 1 ? Rows(type.Value) / 2 + 1 : Rows(type.Value))};"))));

        // The same values and as many rows, but not in the same places.
        Assert.Equal(["Table ONE"], await Different("update one set a = 4, b = 3 where a = 3;"));
        Assert.Equal(["Table ONE"], await Different("update one set a = 2, b = 2 where a = 1 rows 1;"));
        Assert.Equal(["Table ONE"], await Different("update one set b = case a when 1 then 2 when 2 then 1 else b end where a = 2 or a = 1;"));
        Assert.Equal(["Table ONE", "Table TWO"], await Different("update one set a = 5, b = 5 where a = 2; update two set a = 2, b = 2 where a = 5;"));
    }

    /// <summary>Tables whose own name is wrong cannot be read, and that is not what the user has to hear.</summary>
    [Fact]
    public async Task Old_names_ask_for_their_character_set()
    {
        var file = Location.Parse(_folder.Fixture("fb20-accents"));

        var error = await Assert.ThrowsAsync<UserException>(() => Verifier.Run(file, file, new UpgradeOptions(file, Engine.V50), _folder, TestFolder.Cancel));

        Assert.Contains("names that were stored without a character set", error.Message);
        Assert.Contains("--names-charset", error.Advice);
    }

    [Fact]
    public void Differences_that_are_not_shown_are_counted()
    {
        var differences = Enumerable.Range(1, 40).Select(i => new Difference(Severity.Error, $"Table T{i}", "is missing"))
            .Concat(Enumerable.Range(1, 12).Select(i => new Difference(Severity.Warning, $"View W{i}", "cannot be calculated"))).ToList();
        string Shown(bool inReport)
        {
            using var text = new StringWriter();
            Terminal.ResultView.ShowDifferences(Spectre.Console.AnsiConsole.Create(new() { Ansi = Spectre.Console.AnsiSupport.No, Out = new Spectre.Console.AnsiConsoleOutput(text) }), differences, inReport);
            return text.ToString();
        }

        Assert.Equal(52, Shown(false).Split('\n').Count(line => line.Contains("is missing") || line.Contains("cannot be calculated")));
        Assert.Contains("    and 10 more, listed in the report", Shown(true));
        Assert.Contains("    Note: and 2 more, listed in the report", Shown(true));
    }
}
