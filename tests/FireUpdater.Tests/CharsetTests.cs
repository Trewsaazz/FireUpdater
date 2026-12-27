using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Tests;

/// <summary>The character sets the program converts from use the tables of Windows. Firebird has its own.</summary>
public sealed class CharsetTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    /// <summary>However a text is cut into pieces, the answer is that for the whole.</summary>
    [Fact]
    public void Text_in_pieces_is_judged_like_the_whole()
    {
        var random = new Random(1);
        var valid = 0;
        for (var round = 0; round < 20000; round++)
        {
            var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, random.Next(12)).Select(_ => random.Next(5) switch { 0 => "a", 1 => "ñ", 2 => "€", 3 => "😀", _ => "\u07FF" })));
            if (text.Length > 0 && random.Next(3) == 0) text[random.Next(text.Length)] = (byte)random.Next(256);
            if (random.Next(5) == 0) text = text[..random.Next(text.Length + 1)];
            var check = new Utf8Check();
            for (var rest = text.AsSpan(); rest.Length > 0;)
            {
                var size = random.Next(1, Math.Min(rest.Length, 6) + 1);
                check.Add(rest[..size]);
                rest = rest[size..];
            }
            Assert.True(TextRepair.IsValidUtf8(text) == check.IsValid, Convert.ToHexString(text));
            if (check.IsValid) valid++;
        }
        Assert.InRange(valid, 5000, 19000);
    }

    [Theory]
    [InlineData("61EDA0BDEDB88062", "61F09F988062")] // a, two halves, b
    [InlineData("EDA0BDEDB880EDA0B5EDB292", "F09F9880F09D9292")]
    [InlineData("C3B1", null)] // right as it is
    [InlineData("F1", null)] // not Unicode
    [InlineData("EDA0BDEDB880F1", null)]
    [InlineData("EDA0BD", null), InlineData("EDB880EDA0BD", null), InlineData("EDA0BDEDB8", null)] // one half, the wrong way round, cut off
    [InlineData("EDA0BDE3B481", null)] // one half and a letter
    public void Two_halves_make_a_letter(string bytes, string? whole) =>
        Assert.Equal(whole, TextRepair.JoinHalves(Convert.FromHexString(bytes)) is { } joined ? Convert.ToHexString(joined) : null);

    /// <summary>Windows gives these a place in the private area, and Firebird refuses them.</summary>
    [Theory]
    [InlineData("WIN1255", 0xD9), InlineData("TIS620", 0xDB), InlineData("WIN1253", 0xAA)]
    public void A_byte_that_means_nothing_is_no_letter(string charset, byte value) =>
        Assert.False(TextRepair.TryDecode(TextRepair.ForCharset(charset)!, [value], out _));

    [Fact]
    public async Task Every_character_means_the_same_to_Firebird()
    {
        var database = _folder.File("any.fdb");
        await _folder.Sql("5.0", database, "", create: "");
        // For each byte, or pair of bytes, the UTF-8 that Firebird makes of it, or nothing when it refuses.
        string Query(string charset, string bytes, int last) => $"""
            execute block returns (x varchar(8000)) as
            declare i integer = 0; declare b varchar(2) character set octets; declare c varchar(2) character set {charset}; declare u varchar(8) character set utf8;
            begin
              x = '';
              while (i <= {last}) do
              begin
                begin
                  b = {bytes};
                  c = b; u = c;
                  x = x || hex_encode(cast(u as varchar(8) character set octets));
                  when any do begin end
                end
                x = x || ',';
                i = i + 1;
              end
              suspend;
            end
            """;
        const string Octet = "cast(ascii_char(i) as char(1) character set octets)";
        var different = new List<string>();
        await Parallel.ForEachAsync(TextRepair.Charsets, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = TestFolder.Cancel }, async (charset, _) =>
        {
            var encoding = TextRepair.ForCharset(charset)!;
            var leads = encoding.IsSingleByte ? [-1] : Enumerable.Range(0x80, 0x80).Prepend(-1).ToArray();
            var answers = await _folder.Values("5.0", database, leads.Select(lead => Query(charset, lead < 0 ? Octet : $"x'{lead:X2}' || {Octet}", 255)));
            for (var l = 0; l < leads.Length; l++)
            {
                var theirs = answers[l].Split(',');
                for (var i = 0; i < 256; i++)
                {
                    byte[] bytes = leads[l] < 0 ? [(byte)i] : [(byte)leads[l], (byte)i];
                    var firebird = Encoding.UTF8.GetString(Convert.FromHexString(theirs[i]));
                    // What we refuse needs no agreement. Firebird makes NUL or a replacement sign of what it does not know.
                    if (!TextRepair.TryDecode(encoding, bytes, out var ours) || ours == firebird || firebird is "" or "\0" || firebird.Contains('\uFFFD')) continue;
                    // The Asian sets write some signs in another way. BIG_5 has kana where Windows has private characters,
                    // which a program on Windows turns back into the same bytes.
                    if (!encoding.IsSingleByte && !(ours + firebird).Any(IsLetter) || ours.Any(letter => letter is >= '\uE000' and <= '\uF8FF')) continue;
                    lock (different) different.Add($"{charset} {Convert.ToHexString(bytes)}: {ours}, {firebird}");
                }
            }
        });
        Assert.Equal(["DOS864 25: %, \u066A"], different); // Windows keeps the percent sign, which every program expects

        static bool IsLetter(char letter) => letter is >= '\u3041' and <= '\u30FA' or >= '\u3400' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7A3' or >= '\uF900' and <= '\uFAFF';
    }

    /// <summary>
    /// Old versions store any byte in ASCII. The new ones cannot read such a CHAR, restore such a blob, or store such a
    /// text again, so these columns get no character set.
    /// </summary>
    [Theory]
    [InlineData("3.0", 3, true), InlineData("4.0", 1, true), InlineData("5.0", 3, true), InlineData("5.0", 3, false)]
    public async Task Accented_letters_in_ASCII_arrive_and_can_still_be_stored(string target, int dialect, bool isAccented)
    {
        string Bytes(string text) => $"_none x'{Convert.ToHexString(Encoding.Latin1.GetBytes(isAccented ? text : text.Replace('ñ', 'n')))}'";
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, $"""
            create domain word as varchar(20) default 'x' check (value <> 'no');
            create table t (id integer not null primary key, v varchar(20) unique, c char(10), b blob sub_type text, d word, both_ computed by (v || c), other varchar(5) character set win1252);
            create table child (id integer not null primary key, v varchar(20) references t (v));
            create view w (v, c) as select v, c || _none '!' from t;
            create index ix_c on t (c, d);
            create descending index ix_e on t computed by (upper(c));
            set term ^;
            create procedure p (a varchar(20)) returns (o varchar(20)) as begin o = a; suspend; end^
            set term ;^
            insert into t (id, v, c, b, d, other) values (1, {Bytes("niño")}, {Bytes("añ")}, {Bytes("blob ñ")}, {Bytes("ñ")}, 'plain');
            insert into t (id, v, c, b, d) values (2, 'plain', null, '', 'x');
            insert into child values (1, {Bytes("niño")});
            """, create: "default character set ascii", dialect: dialect);

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(isAccented, result.Problems.Any(problem => problem is { Kind: ProblemKind.Automatic, Title: "4 columns in ASCII hold accented letters" or "5 columns in ASCII hold accented letters" }));
        // The bytes, because no version turns these into another character set.
        var columns = new[] { "v", "c", "b", "d", "both_", "v || c", "upper(v)" }.Select(value => $"select cast({value} as varchar(60) character set octets) from t where id = 1").Append("select cast(v || c as varchar(60) character set octets) from w where octet_length(v) = 4").ToList();
        Assert.Equal(await _folder.Values("2.5", source, columns), await _folder.Values(target, result.Output!.Path, columns));
        Assert.Equal(isAccented ? ["0", "0", "53"] : new[] { "2", "2", "53" }, await _folder.Values(target, result.Output.Path, new[] { "V", "D", "OTHER" }.Select(name => $"select cast(f.rdb$character_set_id as integer) from rdb$fields f join rdb$relation_fields r on r.rdb$field_source = f.rdb$field_name where r.rdb$relation_name = 'T' and r.rdb$field_name = '{name}'")));
        if (!isAccented) return;

        // What the program of the user does the next day.
        await _folder.Sql(target, result.Output.Path, $"insert into t (id, v, c, b, d) values (3, {Bytes("ñandú")}, {Bytes("é")}, {Bytes("é")}, {Bytes("é")}); insert into child values (2, {Bytes("ñandú")});", dialect: dialect);
        Assert.Equal("1", await _folder.Value(target, result.Output.Path, "select count(*) from t where v = (select v from child where id = 2)"));
        var again = await Verifier.Run(Location.Parse(source), Location.Parse(result.Output.Path), new UpgradeOptions(Location.Parse(source), Engine.V50), _folder, TestFolder.Cancel);
        Assert.Equal(["Table CHILD", "Table T"], again.Where(difference => difference.Severity == Severity.Error).Select(difference => difference.What).Order());
    }

    /// <summary>The engine itself lists them, so a new one is included without work.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task Every_collation_of_every_character_set_arrives(string engine)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, "", create: "page_size 16384");
        // Values gives at most a hundred rows for each query.
        var collations = await _folder.Values(engine, source, new[] { "< 20", "between 20 and 49", "> 49" }.Select(part => $"""
            select trim(c.rdb$character_set_name) || ' collate ' || trim(l.rdb$collation_name) || iif(c.rdb$bytes_per_character = 1 and c.rdb$character_set_id not in (0, 2), ' ', '')
            from rdb$collations l join rdb$character_sets c on c.rdb$character_set_id = l.rdb$character_set_id where c.rdb$character_set_id {part}
            """));
        Assert.True(collations.Count > 140, $"{collations.Count}");
        // Sets of one byte a letter get all bytes, the others only those that are a letter alone.
        await _folder.Sql(engine, source, "set term ^;\n" + string.Concat(collations.Select((collation, i) => $"""
            create table t{i:000} (id integer not null primary key, v varchar(20) character set {collation}, f char(3) character set {collation})^ commit^
            create index i{i:000} on t{i:000} (v)^ create descending index d{i:000} on t{i:000} (f, v)^ commit^
            execute block as declare n integer = 33; begin while (n < {(collation.EndsWith(' ') ? 256 : 127)}) do begin insert into t{i:000} values (:n, 'a' || ascii_char(:n) || 'B ', ascii_char(:n)); n = n + 7; when any do n = n + 7; end end^ commit^

            """)) + "set term ;^");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(collations.Count, result.Tables);
        Assert.Empty(result.Problems);
    }

    /// <summary>Before 4.0 only the bytes counted in UNICODE_FSS, three for each letter. A plain restore fails, or cuts a CHAR off.</summary>
    [Theory]
    [InlineData("2.5", "3.0"), InlineData("2.5", "4.0"), InlineData("2.5", "5.0"), InlineData("3.0", "5.0")]
    public async Task Text_longer_than_its_column_arrives_whole(string engine, string target)
    {
        var source = _folder.File("source.fdb");
        // 3.0 cannot calculate the longest of the mixed ones, and the comparison says so.
        await _folder.Sql(engine, source, $$"""
            create domain word as varchar(10) character set unicode_fss default 'x' not null check (value <> 'no');
            create table t (id integer not null primary key, v varchar(10) character set unicode_fss not null constraint uq_v unique, c char(10) character set unicode_fss, d word, right_ varchar(10) character set unicode_fss, twice computed by (d || v), u varchar(5) character set utf8 default 'ab', mixed computed by (u || {{(target == "3.0" ? "'x'" : "v")}}));
            create table child (id integer not null primary key, v varchar(10) character set unicode_fss constraint fk_v references t (v) on update cascade);
            create table more (id integer not null primary key, d word);
            create view w (v, louder) as select v, upper(v) from t;
            create index ix_c on t (c);
            insert into t (id, v, c, d, right_) values (1, _unicode_fss 'thirty letters, all of them ok', _unicode_fss 'twenty-eight letters, not 10', _unicode_fss 'eleven ñ ab', _unicode_fss 'ñññññ€€€€€');
            insert into t (id, v, c, d) values (2, _unicode_fss 'short', _unicode_fss 'short', _unicode_fss 'short');
            insert into child values (1, _unicode_fss 'thirty letters, all of them ok');
            insert into more values (1, _unicode_fss 'fourteen chars');
            """, create: "default character set win1252");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        if (engine == "3.0")
        {
            var problem = Assert.Single(result.Problems);
            Assert.Equal((ProblemKind.Blocks, true), (problem.Kind, problem.Advice.Contains("T.C 28, T.D 11, T.V 30")));
            // What it says helps.
            await _folder.Sql(engine, source, """
                alter table child drop constraint fk_v; alter table t drop constraint uq_v; commit;
                alter table t alter v type varchar(30) character set unicode_fss; alter table t alter c type char(28) character set unicode_fss;
                alter table child alter v type varchar(30) character set unicode_fss; alter domain word type varchar(14) character set unicode_fss;
                """);
            result = await _folder.Upgrade(_folder.Options(source, target));
            Assert.True(result.Verified, UpgradeTests.Describe(result));
            return;
        }
        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.DoesNotContain(result.Differences, difference => difference.Severity == Severity.Warning);
        Assert.Equal(target != "3.0", result.Problems.Any(problem => problem.Kind == ProblemKind.Automatic && problem.Items.Contains("T.C: ID = 1") && !problem.Items.Contains("T.RIGHT_: ID = 1")));
        string[] queries = ["select v || '/' || d || '/' || right_ from t where id = 1", "select char_length(trim(c)) from t where id = 1", "select twice from t where id = 1", "select mixed from t where id = 1", "select v || louder from w where v starting with 'thirty'", "select d from more", "select v from child", "select d from t where id = 2"];
        Assert.Equal(await _folder.Values(engine, source, queries), await _folder.Values(target, result.Output!.Path, queries));
        Assert.Equal("0", await _folder.Value(target, result.Output.Path, "select count(*) from rdb$fields where rdb$character_set_id = 4 and rdb$character_length > 0 and rdb$field_length <> 4 * rdb$character_length and rdb$system_flag = 0"));
        // Keys, their indexes and rules are there again.
        await Assert.ThrowsAnyAsync<Exception>(() => _folder.Sql(target, result.Output.Path, "insert into child values (2, 'nobody');"));
        await Assert.ThrowsAnyAsync<Exception>(() => _folder.Sql(target, result.Output.Path, "insert into t (id, v, d) values (3, 'short', 'x');"));
        await Assert.ThrowsAnyAsync<Exception>(() => _folder.Sql(target, result.Output.Path, "insert into t (id, v, d) values (3, 'new', 'no');"));
        Assert.Equal("0", await _folder.Value(target, result.Output.Path, "select count(*) from rdb$indices where rdb$index_inactive = 1"));
    }

    /// <summary>3.0 still takes it.</summary>
    [Fact]
    public async Task Text_too_long_for_any_column_in_UNICODE_FSS_is_said_beforehand()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table t (id integer not null primary key, v varchar(10000) character set unicode_fss); insert into t values (1, rpad(_none '', 20000, _none 'a'));", create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.Null(result.Output);
        Assert.Contains(result.Problems, problem => problem.Kind == ProblemKind.Blocks && problem.Items.Contains("T.V: ID = 1") && problem.Advice.Contains("T.V 20,000") && problem.Advice.Contains("BLOB SUB_TYPE TEXT"));

        result = await _folder.Upgrade(_folder.Options(source, "3.0"));
        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Empty(result.Problems);
    }

    /// <summary>Firebird 2.0 stored any bytes. An accented letter has one byte there and two in UTF-8, so a full column becomes too short.</summary>
    [Theory]
    [InlineData("3.0"), InlineData("5.0")]
    public async Task Repaired_text_that_outgrows_its_column_arrives_whole(string target)
    {
        using var server = new PrivateServer("Firebird-2.0.7");
        var (made, source) = (server.PathOf("grow.fdb"), _folder.File("source.fdb"));
        var (full, wide) = (new string('a', 29) + "ñ", new string('ñ', 30));
        await File.WriteAllTextAsync(_folder.File("make.sql"), $"""
            create database '{server.Host}:{made}' user 'SYSDBA' password '{PrivateServer.Password}' page_size 8192;
            create table t (id integer not null primary key, v varchar(10) character set unicode_fss not null unique, c char(10) character set unicode_fss);
            create table child (id integer not null primary key, v varchar(10) character set unicode_fss references t (v));
            commit;
            insert into t values (1, '{full}', '{full}');
            insert into t values (2, '{wide}', '{wide}');
            insert into t values (3, 'señor', 'señor');
            insert into child values (1, '{full}');
            commit;

            """, Encoding.Latin1, TestFolder.Cancel);
        server.RunHere("bin/isql.exe", "-q", "-bail", "-i", _folder.File("make.sql"));
        File.Copy(made, source);

        var result = await _folder.Upgrade(_folder.Options(source, target) with { DataCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal([full, wide, "señor", full], await _folder.Values(target, result.Output!.Path, ["select v from t order by id", "select v from child"]));
        Assert.Equal([full, wide, "señor"], await _folder.Values(target, result.Output.Path, ["select trim(c) from t order by id"]));
    }

    /// <summary>Firebird itself refuses such bytes in UTF8, but not in every version. Here ten letters in both columns turn out to be fifteen.</summary>
    [Fact]
    public async Task Repaired_text_that_outgrows_a_UTF8_column_is_named()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table t (id integer not null primary key, f varchar(10) character set unicode_fss, u varchar(20) character set utf8); insert into t values (1, _utf8 'abcdeñññññ', _utf8 'abcdeñññññ');
            create table other (id integer not null primary key, u varchar(10) character set utf8);
            """, create: "");
        ProblemTests.Patch(source, "abcde\u00F1\u00F1\u00F1\u00F1\u00F1"u8, "abcdeEspa\u00F1a, 16");
        var options = _folder.Options(source) with { DataCharset = "WIN1252" };

        var result = await _folder.Upgrade(options);

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal("abcdeEspaña, 16/abcdeEspaña, 16", await _folder.Value("5.0", result.Output!.Path, "select f || _utf8 '/' || u from t"));

        await _folder.Sql("2.5", source, "insert into other values (1, _utf8 'vwxyzñññññ');");
        ProblemTests.Patch(source, "vwxyz\u00F1\u00F1\u00F1\u00F1\u00F1"u8, "vwxyzEspa\u00F1a, 16");
        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(options with { Output = new Location(null, _folder.File("second.fdb")) }));
        Assert.Contains("OTHER.U: vwxyzEspaña, 16", error.Message);
        Assert.Contains("in the original", error.Advice);
    }

    /// <summary>A domain gives a column its character set, and the rows stay as they are. No version can read them then, and nothing is damaged.</summary>
    [Theory]
    [InlineData("2.5", "none", "utf8"), InlineData("2.5", "none", "unicode_fss"), InlineData("2.5", "win1252", "ascii"), InlineData("3.0", "none", "utf8"), InlineData("3.0", "none", "ascii"), InlineData("4.0", "none", "utf8"), InlineData("4.0", "win1252", "win1251")]
    public async Task Text_whose_column_got_another_character_set_is_not_called_damaged(string engine, string before, string charset)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, $"""
            create domain modern as varchar(10) character set {charset};
            create table t (id integer not null primary key, v varchar(10) character set {before}, w varchar(10) character set {before}, ok varchar(10), b blob sub_type text);
            create table fine (id integer not null primary key, v varchar(10)); insert into fine values (1, 'plain'); commit;
            insert into t values (1, _win1252 x'45737061F161', 'x', 'plain', 'x'); insert into t values (2, 'plain', _win1252 x'F1616E64FA', null, null); commit;
            alter table t alter v type modern; alter table t alter w type modern; alter table t alter ok type modern; alter table fine alter v type modern;
            """, create: "");

        var problem = Assert.Single((await _folder.Check(_folder.Options(source))).Problems, problem => problem.Kind == ProblemKind.Blocks);

        Assert.Equal("T: V, W", Assert.Single(problem.Items));
        Assert.DoesNotContain("damaged file", problem.Advice);
        // What it says helps.
        var statements = System.Text.RegularExpressions.Regex.Matches(problem.Advice, "(CREATE|ALTER) [^;]+;").Select(match => match.Value).ToList();
        Assert.Equal(2, statements.Count);
        await _folder.Sql(engine, source, $"{statements[0]} commit; {statements[1].Replace("ALTER C ", "ALTER V ")} {statements[1].Replace("ALTER C ", "ALTER W ")}");
        var result = await _folder.Upgrade(_folder.Options(source));
        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal("1", await _folder.Value("5.0", result.Output!.Path, "select count(*) from t a join t b on b.id = 2 where a.id = 1 and cast(a.v as varchar(10) character set octets) = x'45737061F161' and cast(b.w as varchar(10) character set octets) = x'F1616E64FA'"));
    }

    /// <summary>A key takes up to a quarter of a page.</summary>
    [Theory]
    [InlineData(4096, 300, "create index ix on t (v);", 16384), InlineData(8192, 500, "create index ix on t (n, v);", 32768), InlineData(8192, 190, "create index ix on t (n, v);", 16384), InlineData(8192, 190, "create index ix on t (v);", 8192), InlineData(8192, 600, "create index ix on t computed by (upper(v));", 32768), InlineData(8192, 600, "", 8192)]
    public async Task A_longer_column_gets_pages_that_its_index_fits_in(int page, int letters, string index, int expected)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, $"create table t (id integer not null primary key, n integer, v varchar({letters}) character set unicode_fss); {index} commit; insert into t values (1, 5, rpad('', {letters * 3 - 5}, 'a'));", create: $"page_size {page}");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(expected, HeaderPage.Read(result.Output!.Path).PageSize);
    }

    /// <summary>
    /// A database notes the version of the ICU library its Unicode collations were made with, on Linux often another one.
    /// The engine then reads no table that uses them, and the database was called damaged.
    /// </summary>
    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task A_database_made_with_another_ICU_library_can_be_upgraded(string engine)
    {
        var source = _folder.File("source.fdb");
        await ForeignIcu(_folder, engine, source);

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(4, result.Rows);
        Assert.Contains(result.Repairs, repair => repair.Contains("taken over from another version of the ICU library"));
        Assert.DoesNotContain(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Contains(result.Problems, problem => problem.Advice.Contains("run this there once"));
        Assert.Equal(["1", "1", "1"], await _folder.Values("5.0", result.Output!.Path, ["select id from t where name = _utf8 'ANA'", "select count(*) from connected",
            "select id from t where num < _utf8 'x10'"]));

        // Comparing two files adapts its copies too.
        var file = Location.Parse(source);
        Assert.DoesNotContain(await Verifier.Run(file, result.Output, _folder.Options(source), _folder, TestFolder.Cancel), difference => difference.Severity == Severity.Error);
    }

    /// <summary>Found with a real database from Linux: 3.0 for Windows knows no languages, and called its backup damaged.</summary>
    [Fact]
    public async Task A_collation_with_a_language_is_read_through_its_server()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("3.0", source, "create collation german for utf8 from unicode 'NUMERIC-SORT=1'; create table t (id integer not null primary key, name varchar(20) collate german); commit; insert into t values (1, 'Ana');", create: "default character set utf8");
        Assert.Equal(0, (await Tool.Run(Engine.V30, "gbak", ["-b", source, "source.fbk"], _folder.Path, null, null, null, TestFolder.Cancel)).ExitCode);
        ProblemTests.Patch(source, "NUMERIC-SORT=1"u8, "LOCALE=de_DE_X");
        ProblemTests.Patch(_folder.File("source.fbk"), "NUMERIC-SORT=1"u8, "LOCALE=de_DE_X");

        var problem = Assert.Single((await _folder.Upgrade(_folder.Options(source))).Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Contains("rules of a language", problem.Title);
        Assert.Equal(["GERMAN"], problem.Items);
        Assert.Contains("SERVER:DATABASE", problem.Advice);
        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(_folder.Options(_folder.File("source.fbk"))));
        Assert.Contains("rules of a language", error.Message);
        var file = Location.Parse(source);
        Assert.Contains("rules of a language", (await Assert.ThrowsAsync<UserException>(() => Verifier.Run(file, file, _folder.Options(source), _folder, TestFolder.Cancel))).Message);
    }

    /// <summary>With a trigger that would write a second row if anyone connected to the copy as a program does.</summary>
    internal static async Task ForeignIcu(TestFolder folder, string engine, string file)
    {
        var isOld = engine == "2.5";
        await folder.Sql(engine, file, $$"""
            create collation numeric_ for utf8 from unicode 'NUMERIC-SORT=1'; commit;
            create table t (id integer not null primary key, name varchar(20) not null unique collate unicode_ci, other varchar(20) collate unicode, num varchar(20) collate numeric_);
            create table connected (id integer);
            create table plain (id integer);
            create index ix_other on t (other);
            commit;
            insert into t values (1, 'Ana', 'x9', 'x9'); insert into t values (2, 'Žofie', 'x10', 'x10');
            insert into plain values (1);
            insert into connected values (1);
            commit;
            set term ^;
            create trigger on_connect on connect as begin insert into connected values (2); end^
            set term ;^
            {{(isOld ? "commit; update rdb$collations set rdb$specific_attributes = 'COLL-VERSION=49.192.5.42' where rdb$collation_name starting with 'UNICODE_CI' or rdb$collation_name = 'UNICODE'; update rdb$collations set rdb$specific_attributes = 'COLL-VERSION=49.192.5.42;NUMERIC-SORT=1' where rdb$collation_name = 'NUMERIC_';" : "")}}
            """, create: "default character set utf8");
        if (engine == "3.0") ProblemTests.Patch(file, "COLL-VERSION=58.0.6.50"u8, "COLL-VERSION=58.0.6.48");
        if (engine == "4.0") ProblemTests.Patch(file, "COLL-VERSION=153.88"u8, "COLL-VERSION=153.80");
    }
}
