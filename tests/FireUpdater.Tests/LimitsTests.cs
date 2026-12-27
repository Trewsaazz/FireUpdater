using System.Text;
using System.Text.RegularExpressions;

namespace FireUpdater.Tests;

/// <summary>
/// Every type at its limits. The result is not only judged by our own comparison: isql writes both databases as text, gfix
/// looks through the new one, and it has to survive another backup and restore.
/// </summary>
public sealed partial class LimitsTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData("2.5", 1), InlineData("2.5", 3), InlineData("3.0", 3), InlineData("4.0", 3)]
    public async Task Every_type_at_its_limits_arrives_as_it_was(string engine, int dialect)
    {
        var columns = Columns(engine, dialect).ToList();
        var tables = columns.Select((_, i) => $"select * from t{i} order by id;")
            .Append("select id, char_length(b), octet_length(x), hash(x) from big order by id;")
            .Append("select * from wide order by id;").Append("select * from single order by a;").Append("select * from altered order by id;");
        var source = _folder.File("limits.fdb");
        await _folder.Sql(engine, source, string.Join('\n', columns.Select((column, i) => $"create table t{i} (id integer not null primary key, v {column.Type});").Append("commit;")
            .Concat(columns.SelectMany((column, i) => column.Values.Prepend("null").Select((value, id) => $"insert into t{i} values ({id}, {value});")))) + $"""

            create table big (id integer not null primary key, b blob sub_type binary, x blob sub_type text segment size 1);
            create table wide (id integer not null primary key, {string.Join(", ", Enumerable.Range(1, 999).Select(i => $"w{i} smallint"))});
            create table single (a integer);
            create table empty (a integer, b blob);
            create table altered (id integer not null primary key, a smallint, b varchar(5));
            commit;
            set term ^;
            execute block as declare n integer = 0; declare size integer; declare b blob sub_type text character set none; begin
                for select 1 from rdb$database union all select 32767 from rdb$database union all select 32768 from rdb$database
                    union all select 65535 from rdb$database union all select 65536 from rdb$database union all select 1000000 from rdb$database into :size do
                begin
                    n = n + 1; b = '';
                    while (char_length(b) < size) do b = b || rpad(_win1252 '', minvalue(size - char_length(b), 10000), _win1252 'Az09 ');
                    insert into big values (:n, :b, :b);
                end
            end^
            set term ;^
            insert into wide (id, w1, w999) values (1, 2, 3);
            insert into wide (id) values (2);
            insert into single values (null); insert into single values (7); insert into single values (7);
            insert into altered values (1, 5, 'x');
            commit;
            {string.Join('\n', Enumerable.Range(1, 20).Select(i => $"alter table altered add n{i} integer default {i} not null; commit; insert into altered (id, a, b) values ({i + 1}, {i}, 'y{i}'); commit;"))}
            alter table altered alter a type integer; commit;
            alter table altered alter b type varchar(50); commit;
            alter table altered drop n3; commit;
            insert into altered (id, a, b) values (99, 100000, 'longer than it could be before');
            """, create: "page_size 8192 default character set win1252", dialect: dialect);

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        var output = result.Output!.Path;
        Assert.Equal(await Export(engine, source), await Export("5.0", output));
        await Tool("gbak", "-b", output, _folder.File("again.fbk"));
        await Tool("gbak", "-c", _folder.File("again.fbk"), _folder.File("again.fdb"));

        async Task<List<string>> Export(string version, string database)
        {
            // Opening a database changes its header, and a source must stay what it was.
            var copy = _folder.File($"export-{version}.fdb");
            File.Copy(database, copy);
            await File.WriteAllTextAsync(_folder.File("export.sql"), $"connect '{copy}' user 'SYSDBA';\nset list on;\nset blobdisplay all;\n{string.Join('\n', tables)}\n", TestFolder.Cancel);
            var exported = await FireUpdater.Tool.Run(new Engine(version), "isql", ["-q", "-bail", "-i", "export.sql"], _folder.Path, "SYSDBA", null, null, TestFolder.Cancel);
            Assert.True(exported.ExitCode == 0, string.Join('\n', exported.Output.TakeLast(5)));
            // The versions write the number of a blob, and a zero, in their own way.
            return exported.Output.Select(line => Spaces().Replace(Zero().Replace(BlobNumber().Replace(line, "blob"), "0"), " ").Trim()).Where(line => line != "").ToList();
        }

        async Task<List<string>> Tool(string tool, params string[] arguments)
        {
            var run = await FireUpdater.Tool.Run(Engine.V50, tool, arguments, _folder.Path, "SYSDBA", null, null, TestFolder.Cancel);
            Assert.True(run.ExitCode == 0, string.Join('\n', run.Output));
            return [.. run.Output.Where(line => line.Trim() != "")];
        }
    }

    /// <summary>Firebird keeps them in five kinds of numbers, depending on the precision, the dialect and the version.</summary>
    [Theory]
    [InlineData("2.5", 1), InlineData("2.5", 3), InlineData("3.0", 3), InlineData("4.0", 3)]
    public async Task Every_precision_and_scale_arrives_as_it_was(string engine, int dialect)
    {
        var source = _folder.File("precise.fdb");
        var types = Enumerable.Range(1, engine == "4.0" ? 38 : 18).SelectMany(precision => Enumerable.Range(0, precision + 1).Select(scale => (precision, scale))).Chunk(150).ToList();
        string Number((int Precision, int Scale) type, string digits) => $"'{digits[..(type.Precision - type.Scale)]}{(type.Precision == type.Scale ? "0" : "")}{(type.Scale == 0 ? "" : ".")}{digits[(type.Precision - type.Scale)..type.Precision]}'";
        var (most, least) = (new string('9', 38), new string('0', 38));
        await _folder.Sql(engine, source, string.Concat(types.Select((some, i) => $"""
            create table n{i} (id integer not null primary key, {string.Join(", ", some.Select(type => $"{(type.precision % 2 == 0 ? "numeric" : "decimal")}({type.precision},{type.scale})").Select((type, n) => $"c{n} {type}"))});
            commit;
            insert into n{i} values (1, {string.Join(", ", some.Select(type => Number(type, most)))});
            insert into n{i} values (2, {string.Join(", ", some.Select(type => Number(type, most).Insert(1, "-")))});
            insert into n{i} values (3, {string.Join(", ", some.Select(type => Number(type, least[..(type.precision - 1)] + "1")))});

            """)), create: "page_size 8192", dialect: dialect);

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(dialect == 1 ? 1 : 0, result.Problems.Count); // that it is dialect 1
        var queries = types.SelectMany((some, i) => new[] { 1, 2, 3 }.Select(id => $"select {string.Join(" || ' ' || ", some.Select((_, n) => $"cast(c{n} as varchar(45))"))} from n{i} where id = {id}")).ToList();
        if (dialect == 3) Assert.Equal(await _folder.Values(engine, source, queries), await _folder.Values("5.0", result.Output!.Path, queries)); // a DOUBLE PRECISION is written in another way
    }

    /// <summary>Around the hour that is skipped or comes twice, half of the world's zones differ from the day before.</summary>
    [Fact]
    public async Task Every_time_zone_arrives_as_it_was()
    {
        var source = _folder.File("zones.fdb");
        await _folder.Sql("4.0", source, """
            create table t (id integer not null primary key, stamp timestamp with time zone, hour_ time with time zone);
            create index ix on t (stamp);
            set term ^;
            execute block as declare zone varchar(63); declare moment varchar(30); declare n integer = 0; begin
                for select trim(rdb$time_zone_name) from rdb$time_zones union all select '+14:00' from rdb$database union all select '-13:59' from rdb$database into zone do
                    for select '2024-03-10 02:30:00' from rdb$database union all select '2024-03-31 01:30:00' from rdb$database union all select '2024-10-27 01:30:00.1234' from rdb$database
                        union all select '2024-11-03 01:30:00' from rdb$database union all select '0002-01-01 00:00:00' from rdb$database union all select '9998-12-31 23:59:59.9999' from rdb$database into moment do
                    begin
                        n = n + 1;
                        insert into t values (:n, cast(:moment || ' ' || :zone as timestamp with time zone), cast(substring(:moment from 12) || ' ' || :zone as time with time zone));
                    end
            end^
            set term ;^
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.InRange(result.Rows, 3000, 10000);
        // Firebird's own words for each: the local time and the name of the zone, of which only a number is stored.
        string[] queries = ["select count(distinct substring(cast(stamp as varchar(90)) from 26)) from t", "select sum(mod(hash(id || substring(cast(stamp as varchar(90)) from 26) || cast(hour_ as varchar(90))), 1000003)) from t",
            // Not in other years: 5.0.5 knows later changes of the rules than 4.0.7, as in Canada, and shows another local time for the same moment.
            "select sum(mod(hash(id || cast(stamp as varchar(90))), 1000003)) from t where extract(year from stamp at time zone 'GMT') = 2024",
            "select sum(mod(hash(id || cast(stamp at time zone 'GMT' as varchar(60)) || cast(hour_ at time zone 'GMT' as varchar(60))), 1000003)) from t"];
        Assert.InRange(int.Parse(await _folder.Value("4.0", source, queries[0])), 500, 1000);
        Assert.Equal(await _folder.Values("4.0", source, queries), await _folder.Values("5.0", result.Output!.Path, queries));
    }

    /// <summary>A row keeps the form it was stored in, and Firebird allows 255 of them for a table before a restore.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("4.0")]
    public async Task A_table_changed_245_times_arrives_whole(string engine)
    {
        var source = _folder.File("changed.fdb");
        await _folder.Sql(engine, source, "create table t (id integer not null primary key, kept varchar(20), a varchar(9)); commit;\n" + string.Concat(Enumerable.Range(1, 245).Select(i => $"""
            insert into t (id, kept, {(i % 5 == 0 ? "a" : i < 6 ? "id" : $"n{i / 5 * 5 - 1}")}) values ({i}, 'row {i}', {i});
            {(i % 5) switch { 0 => $"alter table t alter a type varchar({i / 5 + 10})", 4 => $"alter table t add n{i} integer default {i}", 1 when i > 10 => $"alter table t drop n{i / 5 * 5 - 6}", _ => $"alter table t alter kept type varchar({20 + i})" }};
            commit;

            """).Select(sql => sql.Replace("(id, kept, id) values", "(id, kept, a) values", StringComparison.Ordinal))), create: "page_size 8192");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(245, result.Rows);
        Assert.Equal(await _folder.Value(engine, source, $"select cast(sum(hash(kept || coalesce(a, '-') || coalesce(n244, '-') || coalesce(n239, '-'))) as varchar(60)) from t"),
            await _folder.Value("5.0", result.Output!.Path, "select cast(sum(hash(kept || coalesce(a, '-') || coalesce(n244, '-') || coalesce(n239, '-'))) as varchar(60)) from t"));
    }

    /// <summary>
    /// In a UNICODE_FSS column Firebird keeps an emoji as two halves, which gbak refuses to restore. It is not text in
    /// another character set either.
    /// </summary>
    [Theory]
    [InlineData("2.5", "3.0"), InlineData("2.5", "5.0"), InlineData("3.0", "4.0"), InlineData("4.0", "5.0")]
    public async Task Emoji_in_old_Unicode_columns_stay_what_they_are(string engine, string target)
    {
        var source = _folder.File("emoji.fdb");
        await _folder.Sql(engine, source, $"""
            create table t (id integer not null primary key, f varchar(20) character set unicode_fss, c char(10) character set unicode_fss, u varchar(20) character set utf8,
                b blob sub_type text character set unicode_fss, changed integer default 0);
            create table "odd	name" (id integer not null primary key, "f	f" varchar(10) character set unicode_fss);
            create unique index u_f on t (f);
            insert into t (id, f, c, u, b) values (1, 'a😀b', '😀', '😀', 'text 😀');
            insert into t (id, f, c, u, b) values (2, 'ñ', '€', 'ñ', 'ñ');
            insert into t (id, f) values (3, '{string.Concat(Enumerable.Repeat("😀", 10))}');
            insert into t (id, b) values (4, '{string.Concat(Enumerable.Repeat("long, 𝒜 and ü. ", 800))}');
            update t set b = b || b where id = 4; update t set b = b || b where id = 4; -- too long for a statement
            insert into t (id, c) values (5, '😀😀😀😀😀');
            insert into "odd	name" values (1, '𠜎');
            commit;
            set term ^;
            create trigger t_changed for t before update as begin new.changed = 1; end^
            create trigger t_off for t inactive before update as begin new.changed = 2; end^
            set term ;^
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Problems, problem => problem.Kind == ProblemKind.Automatic && problem.Items.Contains("T.F: 2 rows"));
        // The new engine reads them as what they are, and no trigger took this for a change by a user.
        Assert.Equal(["1", "1", "1", "0", "1"], await _folder.Values(target, result.Output!.Path, ["select count(*) from t where cast(f as varchar(20) character set utf8) = _utf8 x'61F09F988062'", "select count(*) from t where cast(c as varchar(10) character set utf8) = _utf8 x'F09F9880'",
            "select count(*) from t where id = 1 and cast(b as varchar(20) character set utf8) = _utf8 x'7465787420F09F9880'",
            "select sum(changed) from t", "select count(*) from \"odd	name\" where cast(\"f	f\" as varchar(10) character set utf8) = _utf8 x'F0A09C8E'"]));
    }

    /// <summary>No SQL writes these, but functions of a library could, and they are in the file as any other number.</summary>
    [Theory]
    [InlineData("3.0"), InlineData("5.0")]
    public async Task Numbers_that_are_none_and_generators_at_their_ends_are_kept(string target)
    {
        var source = _folder.File("numbers.fdb");
        await _folder.Sql("2.5", source, """
            create generator a; set generator a to 9223372036854775807; create generator b; set generator b to -9223372036854775808;
            create table t (id integer not null primary key, d double precision);
            commit;
            insert into t values (1, 1234.5678); insert into t values (2, 2345.6789); insert into t values (3, 3456.789); insert into t values (4, 4567.891);
            """, create: "");
        foreach (var (before, now) in new[] { (1234.5678, double.PositiveInfinity), (2345.6789, double.NegativeInfinity), (3456.789, double.NaN), (4567.891, double.Epsilon) })
            ProblemTests.Patch(source, BitConverter.GetBytes(before), System.Text.Encoding.Latin1.GetString(BitConverter.GetBytes(now)));

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal("2", await _folder.Value(target, result.Output!.Path, "select count(*) from t where id = 1 and d > 1.7976931348623157e308 or id = 2 and d < -1.7976931348623157e308"));
        Assert.Equal("9223372036854775807 -9223372036854775808", await _folder.Value(target, result.Output!.Path, "select gen_id(a, 0) || ' ' || gen_id(b, 0) from rdb$database"));
    }

    /// <summary>
    /// No Firebird promises an order without ORDER BY, but programs that never asked for one have always seen the same. Many
    /// writers at once, as the gbak of 5.0 can, mix the rows.
    /// </summary>
    [Theory]
    [InlineData("3.0"), InlineData("4.0"), InlineData("5.0")]
    public async Task Rows_keep_the_order_in_which_they_are_read(string target)
    {
        var source = _folder.File("order.fdb");
        await _folder.Sql("2.5", source, """
            create table t (id integer not null, name varchar(60));
            set term ^;
            execute block as declare i integer = 0; begin while (i < 150000) do begin i = i + 1; insert into t values (:i, 'row ' || :i || uuid_to_char(gen_uuid())); end end^
            set term ;^
            commit;
            delete from t where mod(id, 7) = 0;
            commit;
            alter table t add primary key (id);
            create descending index t_name on t (name);
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        // How often a row is followed by one that did not follow it before.
        Assert.Equal("0", await _folder.Value(target, result.Output!.Path, "select jumps from (select sum(iif(id > before, 0, 1)) as jumps from (select id, lag(id, 1, 0) over () as before from t))"));
    }

    /// <summary>These letters came with Unicode 4.1, and Firebird 2.5 has 4.0, to which they have nothing to do with each other.</summary>
    [Fact]
    public async Task Values_that_only_the_new_Unicode_version_calls_the_same_are_kept_and_reported()
    {
        var source = _folder.File("letters.fdb");
        await _folder.Sql("2.5", source, "create table t (id integer not null primary key, a varchar(10) character set utf8 collate unicode_ci); commit; insert into t values (1, 'Ⱥ'); insert into t values (2, 'ⱥ'); commit; create unique index t_a on t (a);", create: "");

        // Not foreseen: see KeyCheck.
        var result = await _folder.Upgrade(_folder.Options(source), isForeseen: false);

        Assert.False(result.Verified);
        Assert.Contains(result.Problems, problem => problem.Title == "1 index could not be built" && problem.Items[0].Contains("T_A"));
        Assert.All(result.Differences.Where(difference => difference.Severity == Severity.Error), difference => Assert.Contains("T_A", difference.What));
        Assert.EndsWith(".not-identical.fdb", result.Output!.Path);
    }

    [Theory]
    [InlineData("3.0"), InlineData("5.0")]
    public async Task Emoji_in_names_arrive(string target)
    {
        var source = _folder.File("names.fdb");
        await _folder.Sql("2.5", source, """
            create table "n😀" (id integer not null primary key, "c😀ñ" varchar(10));
            commit;

            commit;
            insert into "n😀" values (1, 'x');
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains("\"n😀\"", string.Join(' ', result.TableRows.Select(table => $"\"{table.Name}\"")));
        Assert.Equal("x", await _folder.Value(target, result.Output!.Path, Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("select \"c😀ñ\" from \"n😀\""))));
    }

    [GeneratedRegex(@"\b[0-9a-f]+:[0-9a-f]+\b")]
    private static partial Regex BlobNumber();

    [GeneratedRegex(@"\b0\.0+\b")]
    private static partial Regex Zero();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static IEnumerable<(string Type, string[] Values)> Columns(string engine, int dialect)
    {
        var version = double.Parse(engine, System.Globalization.CultureInfo.InvariantCulture);
        var modern = dialect == 3;
        yield return ("smallint", ["0", "1", "-1", "32767", "-32768"]);
        yield return ("integer", ["0", "2147483647", "-2147483648"]);
        if (modern) yield return ("bigint", ["0", "9223372036854775807", "-9223372036854775807 - 1"]);
        if (version >= 4) yield return ("int128", ["0", "170141183460469231731687303715884105727", "-170141183460469231731687303715884105727 - 1"]);
        (int, int)[] precisions = modern ? [(4, 0), (4, 4), (9, 2), (9, 9), (10, 1), (18, 0), (18, 18)] : [(4, 2), (9, 9), (15, 0), (15, 4)];
        if (version >= 4) precisions = [.. precisions, (19, 0), (38, 0), (38, 10), (38, 38)];
        foreach (var (precision, scale) in precisions)
            foreach (var kind in new[] { "numeric", "decimal" })
            {
                string Number(string digits) => scale == 0 ? digits : digits.PadLeft(scale + 1, '0').Insert(Math.Max(digits.Length, scale + 1) - scale, ".");
                var most = Number(new string('9', precision));
                yield return ($"{kind}({precision},{scale})", ["0", Number("1"), $"-{Number("1")}", most, $"-{most}"]);
            }
        yield return ("float", ["0", "-1e0", "3.4e38", "-3.4e38", "1.2e-38", "0.1"]);
        yield return ("double precision", ["0", "-0e0", "1.7e308", "-1.7e308", "1e-300", "0.1", "0.30000000000000004", .. version >= 4 ? ["2.2250738585072014e-308", "5e-324"] : Array.Empty<string>()]);
        yield return ("date", modern ? ["date '0001-01-01'", "date '9999-12-31'", "date '1858-11-17'", "date '2000-02-29'"] : ["'10-JAN-1000'", "'31-DEC-9999'", "'29-FEB-2000'"]);
        if (modern) yield return ("time", ["time '00:00:00.0000'", "time '23:59:59.9999'"]);
        yield return ("timestamp", ["'10-JAN-1000 00:00:00.0000'", "'31-DEC-9999 23:59:59.9999'", "'29-FEB-2000 12:34:56.7891'"]);
        foreach (var charset in new[] { "win1252", "utf8", "none", "octets" })
        {
            string[] accents = charset is "win1252" or "utf8" ? ["_win1252 x'E9F1'"] : [];
            yield return ($"char(5) character set {charset}", ["''", "'a'", "'     '", "'abcde'", "' a '", "ascii_char(0)", .. accents]);
            yield return ($"varchar(5) character set {charset}", ["''", "' '", "'     '", "'a  '", "'abcde'", "ascii_char(0)", "'a' || ascii_char(0) || 'b'", .. accents]);
        }
        yield return ("varchar(32000) character set win1252", ["''", "rpad(_win1252 '', 32000, _win1252 'xyz ')"]);
        foreach (var kind in new[] { "sub_type binary", "sub_type text character set win1252", "sub_type text character set utf8" }) yield return ($"blob {kind}", ["''", "'a'"]);
        if (version >= 3) yield return ("boolean", ["true", "false"]);
        if (version < 4) yield break;
        yield return ("decfloat(16)", ["cast('9.999999999999999E+384' as decfloat(16))", "cast('-1E-383' as decfloat(16))", "cast('-0' as decfloat(16))", "cast('Infinity' as decfloat(16))", "cast('NaN' as decfloat(16))"]);
        yield return ("decfloat(34)", ["cast('9.999999999999999999999999999999999E+6144' as decfloat(34))", "cast('1E-6143' as decfloat(34))", "cast('1.10' as decfloat(34))", "cast('1.1' as decfloat(34))"]);
        yield return ("time with time zone", ["time '00:00:00.0000 +14:00'", "time '23:59:59.9999 -14:00'", "time '12:00 Europe/Madrid'"]);
        yield return ("timestamp with time zone", ["timestamp '0001-01-02 00:00 UTC'", "timestamp '9999-12-30 23:59:59.9999 UTC'", "timestamp '2024-03-31 02:30 Europe/Madrid'", "timestamp '2024-10-27 02:30 Europe/Madrid'"]);
        yield return ("binary(5)", ["x'00FF00FF00'", "x''"]);
        yield return ("varbinary(5)", ["x'00'", "x'0000'", "x''"]);
    }
}
