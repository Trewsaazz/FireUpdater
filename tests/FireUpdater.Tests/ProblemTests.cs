using System.Text;

namespace FireUpdater.Tests;

/// <summary>Old databases that a plain gbak upgrade fails on, or silently leaves half working.</summary>
public sealed class ProblemTests : IDisposable
{
    private readonly TestFolder _folder = new();

    /// <summary>The names are corrected in a copy, which still says where the shadow of the original is.</summary>
    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task A_repair_leaves_the_shadow_of_the_original_alone(bool shadowIsThere)
    {
        var (source, shadow) = (_folder.Fixture("fb20-accents"), _folder.File("source.shd"));
        await _folder.Sql("2.5", source, $"create shadow 1 '{shadow}';");
        if (!shadowIsThere) File.Delete(shadow);
        var before = (TestFolder.Hash(source), shadowIsThere ? TestFolder.Hash(shadow) : "");

        var result = await _folder.Upgrade(_folder.Options(source) with { NameCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(shadowIsThere, File.Exists(shadow));
        Assert.Equal(before, (TestFolder.Hash(source), shadowIsThere ? TestFolder.Hash(shadow) : ""));
    }

    /// <summary>In compiled code a name follows its length. A tab is 9, and "Españoles" has 9 letters.</summary>
    [Fact]
    public async Task A_name_after_a_tab_in_a_text_is_not_taken_for_a_name()
    {
        var source = _folder.Fixture("fb20-accents");
        await _folder.Sql("2.5", source, "create view of_text (t) as select _win1252 x'546F3A0945737061F16F6C6573' from rdb$database; create view of_start (t) as select _win1252 x'0945737061F16F6C6573' from rdb$database;");

        var result = await _folder.Upgrade(_folder.Options(source) with { NameCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(["To:\tEspañoles", "\tEspañoles"], await _folder.Values("5.0", result.Output!.Path,
            ["select cast(t as varchar(20) character set utf8) from of_text", "select cast(t as varchar(20) character set utf8) from of_start"]));
    }

    /// <summary>The key belongs to a table that is corrected. The table that refers to it has nothing wrong.</summary>
    [Fact]
    public async Task A_foreign_key_to_a_corrected_table_stays()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table parent (id integer not null primary key, name varchar(10) character set utf8);
            create table child (id integer not null primary key, p integer references parent on delete cascade); commit;
            insert into parent values (1, 'ESPANAXY'); insert into child values (1, 1);
            """, create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");

        var result = await _folder.Upgrade(_folder.Options(source) with { DataCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        await _folder.Sql("5.0", result.Output!.Path, "delete from parent where name = 'ESPAÑAXY';");
        Assert.Equal("0", await _folder.Value("5.0", result.Output.Path, "select count(*) from child"));
    }

    /// <summary>Taking a permission from someone also takes what they passed on, and what those passed on.</summary>
    [Fact]
    public async Task Permissions_that_were_passed_on_survive_the_correction_of_a_name()
    {
        var source = _folder.Fixture("fb20-accents");
        await _folder.Sql("2.5", source, """
            grant select on plain to pezaqq with grant option; commit;
            grant select on plain to joe with grant option granted by pezaqq; commit;
            grant select on plain to bob granted by joe;
            """);
        Patch(source, "PEZAQQ"u8, "PE\u00D1AQQ");

        var result = await _folder.Upgrade(_folder.Options(source) with { NameCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(["PEÑAQQ", "JOE"], await _folder.Values("5.0", result.Output!.Path,
            ["select trim(rdb$grantor) from rdb$user_privileges where rdb$user = 'JOE'", "select trim(rdb$grantor) from rdb$user_privileges where rdb$user = 'BOB'"]));
    }

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Text_without_a_character_set_stops_with_a_question()
    {
        var result = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb20-charset")));

        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.NeedsAnswer);
        Assert.Equal("WIN1252", problem.Question!.Suggestion);
        Assert.Contains(problem.Items, item => item.Contains("TR_FACTURA"));
        Assert.Contains(problem.Question.Samples, sample => problem.Question.Preview(sample, "WIN1252").Contains("año de la factura"));
        Assert.Null(result.Output);
        Assert.Equal(["fb20-charset.fdb"], _folder.Contents);
    }

    [Theory]
    [InlineData("3.0"), InlineData("4.0"), InlineData("5.0")]
    public async Task Answering_the_question_repairs_the_text(string target)
    {
        var asked = 0;
        var upgrader = new Upgrader(_folder.Options(_folder.Fixture("fb20-charset"), target), _folder) { Ask = question => { asked++; return question.Suggestion; } };

        var result = await upgrader.Upgrade(TestFolder.Cancel);

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(1, asked);
        Assert.Equal("Facturación española", await _folder.Value(target, result.Output!.Path, "select cast(rdb$description as varchar(100)) from rdb$relations where rdb$relation_name = 'FACTURA'"));
    }

    [Fact]
    public async Task Malformed_data_in_unicode_fss_columns_is_repaired_too()
    {
        // Only an engine that trusts its client stores such bytes; writing them over an ASCII value gives the same file.
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table t (id integer not null primary key, name varchar(20) character set unicode_fss, note blob sub_type text character set unicode_fss); insert into t values (1, 'ESPANAXY', 'NOTAXNOTA'); insert into t values (2, 'plain', null);", create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");
        Patch(source, "NOTAXNOTA"u8, "NOTA\u00F1NOTA");

        var stopped = await _folder.Upgrade(_folder.Options(source));
        Assert.Contains(stopped.Problems, problem => problem is { Kind: ProblemKind.NeedsAnswer, Question.AboutNames: false });

        var result = await _folder.Upgrade(_folder.Options(source) with { DataCharset = "WIN1252" });
        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal("ESPAÑAXY", await _folder.Value("5.0", result.Output!.Path, "select name from t where id = 1"));
        var remark = Assert.Single(result.Problems, problem => problem.Title == "Programs that use these columns must connect with a character set now");
        Assert.Equal(["T.NAME", "T.NOTE"], remark.Items);
        Assert.Contains("connect with WIN1252", remark.Advice);
    }

    [Theory]
    [InlineData("3.0"), InlineData("4.0"), InlineData("5.0")]
    public async Task Only_the_wrong_rows_are_corrected_and_no_trigger_notices(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table k (code varchar(10) character set utf8 not null primary key);
            create table t (id integer not null primary key, code varchar(10) character set utf8 references k (code) on update cascade,
                name varchar(20) character set unicode_fss, note varchar(8000) character set utf8, stamp integer default 0, check (code <> 'x'));
            create index t_upper on t computed by (upper(code));
            create exception refused 'no changes';
            insert into k values ('ESPANAXY'); insert into k values ('Perú');
            insert into t (id, code, name, note) values (1, 'ESPANAXY', 'Perú', rpad('', 8000, 'ESPANAXY'));
            insert into t (id, code, name) values (2, 'Perú', 'ESPANAXY');
            commit;
            set term ^;
            create trigger t_bu for t before update as begin new.stamp = 1; exception refused; end^
            create trigger t_off for t inactive before update as begin new.stamp = 2; end^
            set term ;^
            """, create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");

        var stopped = await _folder.Upgrade(_folder.Options(source, target));
        Assert.Contains(stopped.Problems, problem => problem is { Kind: ProblemKind.NeedsAnswer, Question.AboutNames: false });

        var result = await _folder.Upgrade(_folder.Options(source, target) with { DataCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.DoesNotContain(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        var output = result.Output!.Path;
        Assert.Equal("2", await _folder.Value(target, output, "select count(*) from t join k on k.code = t.code where t.stamp = 0"));
        Assert.Equal("2", await _folder.Value(target, output, "select count(*) from t where code in (_utf8 x'45535041C391415859', _utf8 x'506572C3BA') and name in (_utf8 x'45535041C391415859', _utf8 x'506572C3BA')"));
        Assert.Equal("8000", await _folder.Value(target, output, "select char_length(note) from t where id = 1"));
        Assert.Equal("0", await _folder.Value(target, output, "select count(*) from rdb$indices where rdb$index_inactive = 1"));
        Assert.Equal("T_OFF", await _folder.Value(target, output, "select cast(list(trim(rdb$trigger_name)) as varchar(200)) from rdb$triggers where rdb$trigger_inactive = 1 and rdb$trigger_name starting with 'T_'"));
    }

    /// <summary>The old Firebird keeps an emoji as two halves, which are no valid UTF-8 either, but nothing is wrong with them.</summary>
    [Theory]
    [InlineData("3.0"), InlineData("5.0")]
    public async Task Emoji_are_left_alone_when_the_text_beside_them_is_corrected(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table t (id integer not null primary key, name varchar(20) character set unicode_fss, other varchar(20) character set utf8); commit; "
            + "insert into t values (1, 'ESPANAXY', 'x'); insert into t values (2, 'a😀b', 'ESPANAXY'); insert into t values (3, '😀', '😀');", create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");

        var result = await _folder.Upgrade(_folder.Options(source, target) with { DataCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Repairs, repair => repair.StartsWith("2 texts"));
        Assert.Equal(["ESPAÑAXY", "a😀b", "😀", "ESPAÑAXY", "😀"], await _folder.Values(target, result.Output!.Path,
            ["select name from t where id = 1", "select name from t where id = 2", "select name from t where id = 3", "select other from t where id = 2", "select other from t where id = 3"]));
    }

    private async Task<string> TextFromTwoSystems()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table windows (name varchar(20) character set utf8, note blob sub_type text character set utf8);
            create table "Dos" (id integer not null primary key, name varchar(20) character set utf8 not null unique, other varchar(20) character set unicode_fss);
            insert into windows values ('ESPANAXY', 'NOTAXNOTA'); insert into "Dos" values (1, 'MULLERXY', 'OTHERXY');
            """, create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");
        Patch(source, "NOTAXNOTA"u8, "NOTA\u00F1NOTA");
        Patch(source, "MULLERXY"u8, "M\u0081LLERXY"); // means nothing in WIN1252, and ü in DOS850
        Patch(source, "OTHERXY"u8, "OTH\u00A4RXY"); // ¤ in WIN1252, ñ in DOS850
        return source;
    }

    private async Task AssertBothAreRight(UpgradeResult result)
    {
        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(["ESPAÑAXY", "NOTAñNOTA", "MüLLERXY", "OTHñRXY"],
            await _folder.Values("5.0", result.Output!.Path, ["select name from windows", "select cast(note as varchar(20)) from windows", "select name from \"Dos\"", "select other from \"Dos\""]));
    }

    [Theory]
    [InlineData("WIN1252;dos=dos850"), InlineData("Dos.NAME=DOS850;Dos.OTHER=DOS850; WINDOWS = WIN1252")]
    public async Task Each_column_can_have_a_character_set_of_its_own(string charsets)
    {
        var source = await TextFromTwoSystems();
        await AssertBothAreRight(await _folder.Upgrade(_folder.Options(source) with { DataCharset = charsets }));

        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Check(_folder.Options(source) with { DataCharset = charsets + ";DOS.NOTE=DOS850" }));
        Assert.Contains("DOS.NOTE", error.Message);
    }

    [Theory]
    [InlineData("WIN1252;Dos.OTHER=DOS850", "DOS850"), InlineData("WINDOWS=WIN1252", "DOS850"), InlineData("WINDOWS=WIN1252;Dos=WIN1252", "Dos=DOS850;Dos.NAME=DOS850")]
    public async Task A_second_answer_keeps_what_the_first_one_got_right(string first, string second)
    {
        var questions = new List<CharsetQuestion>();
        var upgrader = new Upgrader(_folder.Options(await TextFromTwoSystems()), _folder) { Ask = question => { questions.Add(question); return questions.Count == 1 ? first : second; } };

        await AssertBothAreRight(await upgrader.Upgrade(TestFolder.Cancel));
        Assert.Equal(4, questions[0].Columns.Count);
        Assert.All(questions[1].Columns, column => Assert.StartsWith("Dos.", column));
        Assert.Equal(2, questions.Count);
    }

    [Fact]
    public async Task A_character_set_that_cannot_read_the_text_is_refused_and_another_answer_still_works()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table t (name varchar(20) character set utf8 not null primary key); insert into t values ('ESPANAXY'); comment on table t is 'COMMENTXY';", create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D2AXY");
        Patch(source, "COMMENTXY"u8, "COMM\u00D2NTXY");
        // Greek has nothing at that place.
        var answers = new Queue<string>(["WIN1253", "WIN1253", "WIN1252", "WIN1252"]);
        var titles = new List<string>();
        var upgrader = new Upgrader(_folder.Options(source), _folder) { Ask = _ => answers.Dequeue(), Confirm = result => { titles.AddRange(result.Problems.Select(problem => problem.Title)); return true; } };

        var refused = await _folder.Upgrade(_folder.Options(source) with { NameCharset = "WIN1253", DataCharset = "WIN1253" });
        Assert.Null(refused.Output);
        Assert.Equal(2, refused.Problems.Count(problem => problem.Title.Contains("cannot be read as WIN1253")));

        var result = await upgrader.Upgrade(TestFolder.Cancel);

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Empty(answers);
        Assert.Equal(["Programs that use this column must connect with a character set now"], titles); // and no question any more
        Assert.Equal("ESPAÒAXY", await _folder.Value("5.0", result.Output!.Path, "select name from t"));
        Assert.Equal("COMMÒNTXY", await _folder.Value("5.0", result.Output.Path, "select cast(rdb$description as varchar(50) character set utf8) from rdb$relations where rdb$relation_name = 'T'"));
    }

    /// <summary>The same name, typed by two programs. The old engine sees different bytes.</summary>
    [Theory]
    [InlineData("3.0"), InlineData("5.0")]
    public async Task Texts_that_are_the_same_once_corrected_are_found_before_the_work_starts(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table k (code varchar(10) character set utf8 not null primary key); insert into k values ('ESPANAXY'); insert into k values ('ESPAÑAXY');", create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");

        var result = await _folder.Upgrade(_folder.Options(source, target) with { DataCharset = "WIN1252" });

        Assert.Null(result.Output);
        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Equal(("K has several rows with the same CODE, which must be unique", "CODE = ESPAÑAXY: 2 rows"), (problem.Title, Assert.Single(problem.Items)));
        Assert.Contains("only the same now that the character set is right", problem.Advice);
    }

    /// <summary>Its owner may have done that because of these very rows.</summary>
    [Fact]
    public async Task A_unique_index_that_was_switched_off_is_no_obstacle_and_stays_off()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table t (id integer not null primary key, code varchar(10) character set utf8, name varchar(20) character set utf8);
            create unique index ux on t (code); create index ix on t (name); commit;
            alter index ux inactive; commit;
            insert into t values (1, 'same', 'ESPANAXY'); insert into t values (2, 'same', 'x');
            """, create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");

        var result = await _folder.Upgrade(_folder.Options(source) with { DataCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(["1", "UX"], await _folder.Values("5.0", result.Output!.Path,
            ["select count(*) from rdb$indices where coalesce(rdb$index_inactive, 0) = 1", "select trim(rdb$index_name) from rdb$indices where coalesce(rdb$index_inactive, 0) = 1"]));
    }

    /// <summary>A statement holds 64 KB, so these cannot be written into one.</summary>
    [Fact]
    public async Task Texts_of_many_pages_are_corrected()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table t (id integer not null primary key, note blob sub_type text character set unicode_fss, name varchar(10000) character set unicode_fss, small varchar(20) character set unicode_fss);
            commit;
            insert into t values (1, lpad('', 8000, 'y'), lpad('ESPANAXY', 8000, 'n'), 'SMALNAXY');
            update t set note = note || note || note || note || note;
            update t set note = note || note || note || note || note || 'NOTENAXY';
            """, create: "");
        foreach (var word in new[] { "ESPA", "NOTE", "SMAL" }) Patch(source, System.Text.Encoding.ASCII.GetBytes(word + "NAXY"), word + "\u00D1AXY");

        var result = await _folder.Upgrade(_folder.Options(source) with { DataCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(["200008", "NOTEÑAXY", "8000", "ESPAÑAXY", "SMALÑAXY"], await _folder.Values("5.0", result.Output!.Path,
            ["select char_length(note) from t", "select cast(substring(note from 200001) as varchar(20) character set utf8) from t", "select char_length(name) from t", "select right(name, 8) from t", "select small from t"]));
    }

    [Fact]
    public async Task A_name_that_no_longer_fits_once_corrected_is_named()
    {
        var result = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb20-longnames")) with { NameCharset = "WIN1252" });

        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Equal(["Año_de_la_construcción_del_baño"], problem.Items);
        Assert.Null(result.Output);
    }

    [Theory]
    [InlineData("3.0"), InlineData("4.0"), InlineData("5.0")]
    public async Task Triggers_on_connect_neither_run_nor_stop_an_upgrade(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table log (what varchar(20));
            create exception closed 'closed';
            create collation uni_ci for utf8 from unicode case insensitive;
            create table t (id integer not null primary key, name varchar(20) character set utf8 unique collate uni_ci);
            insert into t values (1, 'Ñandú');
            commit;
            set term ^;
            create trigger at_connect on connect as begin insert into log values ('connect'); exception closed; end^
            set term ;^
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(1, result.Rows);
        Assert.Contains(result.Differences, difference => difference.What.Contains("UNI_CI") && difference.Severity == Severity.Note);
    }

    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("5.0")]
    public async Task A_file_that_is_held_for_a_moment_is_waited_for(string engine)
    {
        var database = _folder.File("held.fdb");
        await _folder.Sql(engine, database, "", create: "");
        FileStream? scanner = null;
        for (var attempt = 0; scanner is null; attempt++)
            try { scanner = new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException) when (attempt < 50) { await Task.Delay(100, TestFolder.Cancel); }
        var release = Task.Delay(1500, TestFolder.Cancel).ContinueWith(_ => scanner.Dispose(), TestFolder.Cancel);

        Assert.Equal("1", await _folder.Value(engine, database, "select 1 from rdb$database"));
        Assert.True(release.IsCompleted);
    }

    /// <summary>The engine opens a file twice, and the second time has another name in its message.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("5.0")]
    public async Task A_file_that_is_held_again_and_again_is_waited_for(string engine)
    {
        var database = _folder.File("held.fdb");
        await _folder.Sql(engine, database, "", create: "");
        using var done = CancellationTokenSource.CreateLinkedTokenSource(TestFolder.Cancel);
        // Straight through Windows: an exception for every refusal is too slow to hit the moment in between.
        // On a small computer three of them never leave the file alone.
        var scanners = Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount / 4, 1, 3)).Select(_ => Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
                if (CreateFile(database, 0x80000000, 0, 0, 3, 0, 0) is var held and not -1) CloseHandle(held);
        }, TestFolder.Cancel)).ToArray();

        for (var i = 0; i < 12; i++) Assert.Equal("1", await _folder.Value(engine, database, "select 1 from rdb$database"));

        await done.CancelAsync();
        await Task.WhenAll(scanners);
    }

    [System.Runtime.InteropServices.DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern nint CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern bool CloseHandle(nint handle);

    private const string SizeOf = "declare external function size_of cstring(200) returns integer by value entry_point 'IB_UDF_strlen' module_name 'ib_udf';\n";

    /// <summary>
    /// Firebird refuses every query for which it looks at such an index, and 2.5 and 3.0 take a minute for each. A large
    /// table was called damaged, because the readers share it with a condition.
    /// </summary>
    [Theory]
    [InlineData("2.5"), InlineData("3.0")]
    public async Task An_index_that_needs_the_library_of_a_vendor_is_named_beforehand(string engine)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, SizeOf + $$"""
            create table big (id integer not null primary key, v varchar(120));
            create table child (id integer not null primary key, big integer references big, check (id > 0));
            create view w as select id, v from big where id > 5;
            set term ^;
            execute block as declare i integer = 0; begin while (i < 40000) do begin i = i + 1; insert into big values (:i, uuid_to_char(gen_uuid()) || uuid_to_char(gen_uuid()) || uuid_to_char(gen_uuid())); end end^
            {{(engine == "2.5" ? "" : "create function twice (v varchar(120)) returns integer as begin return size_of(v) * 2; end^ create package p as begin function thrice (v varchar(120)) returns integer; end^"
                + "create package body p as begin function thrice (v varchar(120)) returns integer as begin return size_of(v) * 3; end end^")}}
            set term ;^
            insert into child values (1, 1);
            commit;
            create index ix_size on big computed by (size_of(v));
            {{(engine == "2.5" ? "" : "create index ix_twice on big computed by (twice(v)); create index ix_pack on big computed by (p.thrice(v));")}}
            commit;
            alter external function size_of module_name 'vendor';
            """, create: "page_size 4096");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.Null(result.Output);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(50));
        Assert.Equal(40001, result.Rows);
        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Equal("An index is calculated with a function from an external library", problem.Title);
        Assert.Equal(engine == "2.5" ? "SIZE_OF (vendor), used by index IX_SIZE"
            : "SIZE_OF (vendor), used by index IX_SIZE, package body P, function TWICE, index IX_PACK through package body P, index IX_TWICE through function TWICE", Assert.Single(problem.Items));
        Assert.Contains("Drop the index in the original", problem.Advice);
    }

    /// <summary>Firebird does not open such a table at all, and the database was called damaged.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("3.0")]
    public async Task A_column_that_needs_the_library_of_a_vendor_is_not_called_damage(string engine)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, SizeOf + $$"""
            create table t (id integer not null primary key, v varchar(20), n computed by (size_of(v)));
            create table plain (id integer);
            create view w as select id, size_of(v) as n from t;
            insert into t (id, v) values (1, 'abc');
            insert into plain values (1);
            {{(engine == "2.5" ? "" : "set term ^; create function twice (v varchar(120)) returns integer as begin return size_of(v) * 2; end^ set term ;^ create table u (id integer, v varchar(20), m computed by (twice(v)));")}}
            commit;
            alter external function size_of module_name 'vendor';
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.Null(result.Output);
        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Contains("calculated with a library that is not here", problem.Title);
        Assert.Equal(engine == "2.5" ? ["T.N calls SIZE_OF (vendor)"] : ["T.N calls SIZE_OF (vendor)", "U.M through function TWICE calls SIZE_OF (vendor)"], problem.Items);
        Assert.Contains("Nothing is damaged", problem.Advice);
        Assert.Contains(result.Problems, problem => problem.Kind == ProblemKind.Attention && Assert.Single(problem.Items).Contains("view W"));

        // The way out that it names. The old server has the library.
        await _folder.Sql(engine, source, $"alter external function size_of module_name 'ib_udf'; commit; drop view w; alter table t drop n; {(engine == "2.5" ? "" : "alter table u drop m;")}");
        result = await _folder.Upgrade(_folder.Options(source));
        Assert.True(result.Verified, UpgradeTests.Describe(result));
    }

    [Theory]
    [InlineData("4.0"), InlineData("5.0")]
    public async Task Old_library_functions_are_replaced_and_other_vendors_are_left_alone(string target)
    {
        var result = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb20-udf"), target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Repairs, repair => repair.StartsWith("2 old library functions"));
        Assert.Contains(result.Repairs, repair => repair.Contains("index"));
        Assert.Equal("3", await _folder.Value(target, result.Output!.Path, "select len from v_len where id = 1"));
        // Firebird's own script would have replaced this one, because it only looks at the name.
        Assert.Equal("terceros", await _folder.Value(target, result.Output.Path, "select rdb$module_name from rdb$functions where rdb$function_name = 'TRUNCATE'"));
        var warning = Assert.Single(result.Problems, problem => problem.Title.Contains("external library"));
        Assert.Contains(warning.Items, item => item.Contains("MI_FUNCION") && item.Contains("P_TERCERO"));
    }

    [Theory]
    [InlineData("4.0"), InlineData("5.0")]
    public async Task Functions_whose_replacement_is_a_plugin_work_too(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            declare external function sdow timestamp, varchar(5) returns parameter 2 entry_point 'SDOW' module_name 'fbudf';
            create table t (id integer not null primary key, born timestamp);
            create index ix_day on t computed by (sdow(born));
            insert into t values (1, '2024-02-29');
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Repairs, repair => repair.Contains("index"));
        Assert.Equal(await _folder.Value("2.5", source, "select sdow(born) from t"), await _folder.Value(target, result.Output!.Path, "select sdow(born) from t"));
    }

    /// <summary>Firebird's script skips these, and even plain SQL that calls them fails after an ordinary upgrade.</summary>
    [Theory]
    [InlineData("4.0"), InlineData("5.0")]
    public async Task Library_functions_with_the_name_of_a_built_in_one_give_the_same_answers(string target)
    {
        var source = _folder.File("source.fdb");
        string[] calls =
        [
            "abs(-2.5e0)", "acos(0.3)", "asin(0.3)", "atan(0.3)", "atan2(0.3, -2)", "bin_and(12, 10)", "bin_or(12, 10)", "bin_xor(12, 10)", "ceiling(-1.5)", "floor(-1.5)", "ceil(-1.5)", "ceil(2.1)",
            "cos(1.1)", "cosh(1.1)", "cot(1.1)", "sin(1.1)", "sinh(1.1)", "tan(1.1)", "tanh(1.1)", "ln(2.5)", "log(2, 10)", "log10(2.5)", "sqrt(2)", "pi()", "sign(-0.5)", "sign(0)",
            "mod(7, 2) / 2", "mod(-7, 3)", "my_div(-7, 2)", "my_frac(-1.25)", "ascii_char(65)", "ascii_val('A')", "ascii_val('\u00D1')", "my_lower('ABC\u00D1X')",
            "'[' || lpad('ab', 7, 'xyz') || ']'", "'[' || lpad('abcdef', 3, 'x') || ']'", "'[' || rpad('ab', 7, 'xyz') || ']'", "coalesce(lpad('ab', -1, 'x'), 'null')",
            "my_strlen('abc ')", "'[' || my_substr('abcdef', 2, 4) || ']'", "'[' || my_substr('abcdef', 5, 9) || ']'", "'[' || my_substr('abcdef', 9, 12) || ']'",
        ];
        string Declare(string name, string arguments, string returns, string? entry = null) => $"declare external function {name} {arguments} returns {returns} entry_point 'IB_UDF_{entry ?? name}' module_name 'ib_udf';";
        string[] one = ["abs", "acos", "asin", "atan", "ceiling", "floor", "cos", "cosh", "cot", "sin", "sinh", "tan", "tanh", "ln", "log10", "sqrt"];
        const string number = "double precision", byValue = "double precision by value", text = "cstring(80) free_it";
        await _folder.Sql("2.5", source, string.Join("\n", [
            .. one.Select(name => Declare(name, number, byValue)),
            Declare("ceil", number, byValue, "ceiling"), Declare("atan2", $"{number}, {number}", byValue), Declare("log", $"{number}, {number}", byValue), Declare("sign", number, "integer by value"),
            .. new[] { "bin_and", "bin_or", "bin_xor" }.Select(name => Declare(name, "integer, integer", "integer by value")),
            Declare("mod", "integer, integer", byValue), Declare("my_div", "integer, integer", byValue, "div"), Declare("my_frac", number, byValue, "frac"),
            Declare("pi", "", byValue), Declare("rand", "", byValue), Declare("ascii_char", "integer", "cstring(1) free_it"), Declare("ascii_val", "char(1)", "integer by value"),
            Declare("my_lower", "cstring(80)", text, "lower"), Declare("\"LOWER\"", "cstring(80)", text, "lower"), Declare("lpad", "cstring(80), integer, cstring(5)", text), Declare("rpad", "cstring(80), integer, cstring(5)", text),
            Declare("my_strlen", "cstring(80)", "integer by value", "strlen"), Declare("my_substr", "cstring(80), smallint, smallint", text, "substr"),
            "commit;",
            "create table t (id integer not null primary key, x double precision, half computed by (mod(id, 2) / 2), positive computed by (abs(x)));",
            "create index ix_abs on t computed by (abs(x));", "insert into t values (3, -2.5);",
            "create view v (a) as select sin(x) from t;",
        ]), create: "default character set win1252");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        // Computed columns are part of the comparison, so stored code was checked with real values too.
        Assert.DoesNotContain(result.Differences, difference => difference.Severity != Severity.Note);
        Assert.Equal([], result.Problems.Where(problem => problem.Kind == ProblemKind.Attention).SelectMany(problem => problem.Items));
        // The connection has no character set, so the bytes have to be those of WIN1252.
        var queries = calls.Select(call => $"select {call.Replace("'\u00D1'", "cast(x'D1' as char(1) character set win1252)").Replace("'ABC\u00D1X'", "'ABC' || cast(x'D1' as char(1) character set win1252) || 'X'")} from rdb$database").ToList();
        var (before, after) = (await _folder.Values("2.5", source, queries), await _folder.Values(target, result.Output!.Path, queries));
        Assert.Equal(calls.Length, before.Count);
        foreach (var (call, was, now) in calls.Zip(before, after)) Assert.True(was == now, $"{call} was {was} and is now {now}");
        Assert.Equal(await _folder.Value("2.5", source, "select a from v"), await _folder.Value(target, result.Output!.Path, "select a from v"));

        // A backup and restore by the owner must keep working, because that is what they will do every night.
        var again = await Tool.Run(new Engine(target), "gbak", ["-b", result.Output.Path, "again.fbk"], _folder.Path, null, null, null, TestFolder.Cancel);
        Assert.Equal(0, again.ExitCode);
        again = await Tool.Run(new Engine(target), "gbak", ["-c", "again.fbk", "again.fdb"], _folder.Path, null, null, null, TestFolder.Cancel);
        Assert.True(again.ExitCode == 0, string.Join("\n", again.Problems));
        Assert.Equal(await _folder.Value(target, result.Output.Path, "select positive || half from t"), await _folder.Value(target, _folder.File("again.fdb"), "select positive || half from t"));
    }

    /// <summary>Compared with the libraries themselves, which the 2.5 engine still has. Firebird's own script fails this in many places.</summary>
    [Theory]
    [InlineData("4.0"), InlineData("5.0")]
    public async Task Library_functions_give_the_answers_they_always_gave(string target)
    {
        const string text = "cstring(80) free_it", number = "double precision by value", whole = "integer by value", described = "by descriptor";
        List<string> declarations = [], calls = [];
        string[] doubles = ["null", "0", "-0e0", "0.5e0", "-0.5e0", "1e0", "-1.5e0", "2.5e0", "0.9999999999999999e0", "4503599627370497.5e0", "-1e18", "1e300"], integers = ["null", "0", "1", "-1", "2", "-3", "7", "255", "256", "257", "2147483647", "-2147483647"];
        string[] texts = ["null", "''", "' '", "'a'", "'ABC'", "' lead'", "'trail  '", "'  both  '", "'Zürich ÑÇ'"], fillers = ["null", "''", "' '", "'x'", "'abc'"], places = ["null", "0", "1", "2", "5", "-1", "32767"], sizes = ["null", "0", "1", "5", "-1", "70"];
        void Ib(string entry, string arguments, string returns, params string[][] values) => Add("ib_udf", "x_" + entry, "IB_UDF_" + entry, arguments, "returns " + returns, values);
        void Add(string module, string name, string entry, string arguments, string returns, params string[][] values)
        {
            declarations.Add($"declare external function {name} {arguments} {returns} entry_point '{entry}' module_name '{module}';");
            calls.AddRange(values.Aggregate(new List<string> { "" }, (lists, next) => lists.SelectMany(list => next.Select(value => list == "" ? value : $"{list}, {value}")).ToList()).Select(list => $"{name}({list})"));
        }
        foreach (var name in new[] { "abs", "atan", "ceiling", "cos", "floor", "frac", "sin" }) Ib(name, "double precision", number, doubles);
        Ib("sign", "double precision", whole, doubles);
        Ib("sqrt", "double precision", number, ["null", "0", "2e0"]);
        Ib("atan2", "double precision, double precision", number, doubles, [.. doubles.Where(value => value != "-0e0")]); // the direction of nothing
        Ib("log", "double precision, double precision", number, ["null", "0", "0.5e0", "2.5e0", "1e300"], ["0.5e0", "1e0", "2.5e0", "1e300"]); // of the second, to the base of the first
        foreach (var name in new[] { "bin_and", "bin_or", "bin_xor" }) Ib(name, "integer, integer", whole, integers, integers);
        foreach (var name in new[] { "mod", "div" }) Ib(name, "integer, integer", number, integers, ["1", "-2", "3", "2147483647"]);
        foreach (var name in new[] { "lower", "ltrim", "rtrim" }) Ib(name, "cstring(80)", text, texts);
        foreach (var name in new[] { "lpad", "rpad" }) Ib(name, "cstring(80), integer, cstring(5)", text, texts, sizes, fillers);
        foreach (var name in new[] { "substr", "substrlen" }) Ib(name, "cstring(80), smallint, smallint", text, texts, places, places);
        Ib("strlen", "cstring(80)", whole, texts);
        Ib("ascii_char", "integer", "cstring(1) free_it", ["null", "0", "1", "65", "200", "255", "256", "321", "-56"]);
        Ib("ascii_val", "char(1)", whole, ["null", "''", "' '", "'A'", "'Ñ'"]);
        // Declared with NULL, and the names from the script that came with the library, which Firebird's own script goes by.
        Add("ib_udf", "n_rtrim", "IB_UDF_rtrim", "cstring(80) null", "returns " + text, texts);
        Add("ib_udf", "n_lpad", "IB_UDF_lpad", "cstring(80) null, integer, cstring(5) null", "returns " + text, texts, sizes, fillers);
        Add("ib_udf", "substr", "IB_UDF_substr", "cstring(80), smallint, smallint", "returns " + text, texts, places, places);
        Add("ib_udf", "u_rtrim", "IB_UDF_rtrim", "cstring(80) character set utf8", "returns cstring(80) character set utf8 free_it", texts); // not that of the database
        calls.Add("char_length(u_rtrim('Zürich ÑÇ'))"); // the same bytes, but more letters in another character set
        Add("ib_udf", "ltrim", "IB_UDF_ltrim", "cstring(300)", "returns cstring(300) free_it", [.. texts, "rpad('', 299, 'long ')"]);

        string[] amounts = ["null", "0", "0.3", "0.4999", "0.49999", "0.5", "-0.3", "-0.5", "-0.51", "-1.4999", "-1.5", "2.5", "12.345", "7", "-7", "-1.0000", "999999999.9999", "-999999999.9999"];
        foreach (var (name, type) in new[] { ("round", "integer"), ("i64round", "numeric(18, 4)") }) Add("fbudf", name, "fbround", $"{type} {described}, {type} {described}", "returns parameter 2", amounts);
        foreach (var (name, type) in new[] { ("truncate", "integer"), ("i64truncate", "numeric(18)") }) Add("fbudf", name, "fbtruncate", $"{type} {described}, {type} {described}", "returns parameter 2", amounts);
        calls.AddRange(["i64round(12.345) / 5", "i64truncate(10.5) / 3", "round(10.5) / 3"]);
        Add("fbudf", "dpower", "power", $"double precision {described}, double precision {described}, double precision {described}", "returns parameter 3", ["null", "0", "2", "-8", "10.25"], ["null", "0", "3", "-2"]);
        foreach (var (name, type) in new[] { ("invl", "integer"), ("dnvl", "double precision") }) Add("fbudf", name, "idNvl", $"{type} {described}, {type} {described}", $"returns {type} {described}", ["null", "1", "12.6"], ["null", "2"]);
        Add("fbudf", "snvl", "sNvl", $"varchar(100) {described}, varchar(100) {described}, varchar(100) {described}", "returns parameter 3", texts, ["null", "'b'"]);
        Add("fbudf", "snullif", "sNullIf", $"varchar(100) {described}, varchar(100) {described}, varchar(100) {described}", "returns parameter 3", [.. texts, "'a' || ascii_char(0)"], ["null", "''", "'a'", "'a '"]);
        Add("fbudf", "inullif", "iNullIf", $"integer {described}, integer {described}", $"returns integer {described}", ["null", "1", "2"], ["null", "1"]);
        Add("fbudf", "sright", "right", $"varchar(100) {described}, smallint, varchar(100) {described}", "returns parameter 3", texts, ["null", "0", "2", "50", "-1"]);
        Add("fbudf", "string2blob", "string2blob", $"varchar(300) {described}, blob", "returns parameter 2", [.. texts, "rpad('', 3000, 'long')"]);
        string[] moments = ["null", "timestamp '2024-01-31 23:59:59.5'", "timestamp '2024-02-29 00:00:00'", "timestamp '1999-12-31 12:00'", "timestamp '0100-01-01 00:00:00.1'"];
        foreach (var name in new[] { "addDay", "addWeek", "addMonth", "addYear", "addMilliSecond", "addSecond", "addMinute", "addHour" })
            Add("fbudf", name, name, "timestamp, integer", "returns timestamp", moments, ["null", "0", "1", "-1", "13", "-13", "50000"]);
        Add("fbudf", "addDay2", "addDay2", "timestamp, integer, timestamp", "returns parameter 3", moments, ["null", "1"]);
        Add("fbudf", "isLeapYear", "isLeapYear", "timestamp", "returns integer by value", [.. moments, "timestamp '2100-01-01'", "timestamp '2000-01-01'"]);
        calls.RemoveAll(call => call.StartsWith("addYear(") && call.EndsWith("50000)"));

        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, string.Join("\n", declarations), create: "default character set win1252");
        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.DoesNotContain(result.Problems, problem => problem.Kind == ProblemKind.Attention);
        static string Known(string call) => $"select '[' || cast({call} as varchar(5000)) || ']' from rdb$database";
        var queries = calls.Select(call => Known(call).Replace("'Zürich ÑÇ'", "_win1252 x'5AFC7269636820D1C7'").Replace("'Ñ'", "_win1252 x'D1'")).ToList();
        var (before, after) = (await _folder.Values("2.5", source, queries), await _folder.Values(target, result.Output!.Path, queries));
        static double Number(string? value) => double.TryParse(value?.Trim('[', ']'), System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : double.NaN;
        var wrong = calls.Zip(before, after).Where(call => call.Second != call.Third && !(Math.Abs(Number(call.Second) - Number(call.Third)) <= 1e-14 * Math.Abs(Number(call.Second)))).Select(call => $"{call.First} was {call.Second} and is now {call.Third}").ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {calls.Count}:\n{string.Join("\n", wrong.Take(30))}");
    }

    /// <summary>SIN becomes the built-in function, by a change in the compiled code, and MOD one written in SQL. Many vendors remove their source.</summary>
    [Theory]
    [InlineData("2.5", false), InlineData("2.5", true), InlineData("3.0", false), InlineData("3.0", true)]
    public async Task Library_functions_are_replaced_in_every_kind_of_code(string engine, bool withoutSource)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, $"""
            declare external function sin double precision returns double precision by value entry_point 'IB_UDF_sin' module_name 'ib_udf';
            declare external function mod integer, integer returns double precision by value entry_point 'IB_UDF_mod' module_name 'ib_udf';
            create domain small as double precision check (value is null or sin(value) < 0.99 and mod(value * 10, 7) <> 6);
            create table t (id integer not null primary key, x small, y double precision, c computed by (sin(x) + mod(id, 2)), constraint ck check (sin(id) > -0.99 and mod(id, 5) <> 4));
            create index ix on t computed by (sin(x) + mod(id, 2));
            create view v (total) as select sum(sin(x) + mod(id, 3)) from t having sin(max(id)) < 2 and mod(count(*), 2) < 2;
            set term ^;
            create trigger tr for t before insert as begin new.y = sin(new.x) + mod(new.id, 3); end^
            create procedure p (a integer) returns (z double precision) as begin for select sin(x) + mod(id, :a) from t where sin(x) < 2 and mod(id, 2) < 2 order by sin(x) into z do suspend; end^
            {(engine == "3.0" ? "create function f (a integer) returns double precision as begin return sin(a) + mod(a, 2); end^ create package k as begin function g (a integer) returns double precision; end^ create package body k as begin function g (a integer) returns double precision as begin return f(a) + sin(a) + mod(a, 2); end end^" : "")}
            set term ;^
            insert into t (id, x) values (1, 0.5);
            insert into t (id, x) values (2, 1.1);
            commit;
            {(withoutSource ? """
                update rdb$procedures set rdb$procedure_source = null where rdb$procedure_name = 'P';
                update rdb$triggers set rdb$trigger_source = null where rdb$system_flag = 0;
                update rdb$relations set rdb$view_source = null where rdb$relation_name = 'V';
                """ + (engine == "3.0" ? "update rdb$functions set rdb$function_source = null where rdb$function_name = 'F';" // it refuses to change the others
                    : "update rdb$fields set rdb$computed_source = null, rdb$validation_source = null where rdb$system_flag = 0 or rdb$system_flag is null; update rdb$indices set rdb$expression_source = null where rdb$index_name = 'IX';") : "")}
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.DoesNotContain(result.Problems, problem => problem.Title.Contains("could not adapt"));
        string[] queries = ["select sum(c) from t", "select sum(y) from t", "select total from v", "select sum(z) from p(4)", "select count(*) from t where sin(x) + mod(id, 2) > 1", .. engine == "3.0" ? ["select f(3) from rdb$database", "select k.g(3) from rdb$database"] : Array.Empty<string>()];
        Assert.Equal(await _folder.Values(engine, source, queries), await _folder.Values("5.0", result.Output!.Path, queries));
        // The rules and the trigger still work for new rows.
        foreach (var refused in new[] { "9, 0.5", "11, 0.5", "3, 1.5", "3, 0.6" }) // MOD and SIN of the table's rule, and of the domain's
            await Assert.ThrowsAnyAsync<Exception>(() => _folder.Sql("5.0", result.Output.Path, $"insert into t (id, x) values ({refused});"));
        await _folder.Sql("5.0", result.Output.Path, "insert into t (id, x) values (3, 0.5);");
        Assert.Equal(["0.4794", "1.4794"], (await _folder.Values("5.0", result.Output.Path, ["select y from t where id = 3", "select c from t where id = 3"])).Select(value => value[..6]));
    }

    [Theory]
    [InlineData("4.0"), InlineData("5.0")]
    public async Task Text_that_looks_like_a_call_of_a_library_function_stays_as_it_is(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            declare external function sin double precision returns double precision by value entry_point 'IB_UDF_sin' module_name 'ib_udf';
            declare external function mod integer, integer returns double precision by value entry_point 'IB_UDF_mod' module_name 'ib_udf';
            create table t (id integer not null primary key, "mod(id, 2)" varchar(40) default 'sin(1) + mod(5, 3)', constraint ck check ("mod(id, 2)" <> 'sin(2)' /* sin(2), mod(1, 2) */));
            create view v (sin) as select 'sin(id) ' || cast(mod(id, 3) as integer) from t -- mod(id, 3);
            ;
            set term ^;
            create procedure mod_p returns (sin varchar(60)) as declare mod integer = 7; begin
              /* mod(:mod, 2) and sin(0) */ sin = 'it''s mod(7, 4) = ' || cast(mod(:mod, 4) as integer) || ' "sin(0)" ' || cast(sin(0) as integer); suspend; -- sin(0)
            end^
            set term ;^
            comment on procedure mod_p is 'calls mod(7, 4)';
            insert into t (id) values (5);
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        string[] queries = ["select \"mod(id, 2)\" from t", "select sin from v", "select sin from mod_p", "select cast(rdb$description as varchar(100)) from rdb$procedures where rdb$procedure_name = 'MOD_P'",
            "select cast(rdb$procedure_source as varchar(2000)) from rdb$procedures where rdb$procedure_name = 'MOD_P'", "select cast(rdb$view_source as varchar(2000)) from rdb$relations where rdb$relation_name = 'V'"];
        var before = await _folder.Values("2.5", source, queries);
        Assert.Equal(["sin(1) + mod(5, 3)", "sin(id) 2", "it's mod(7, 4) = 3 \"sin(0)\" 0"], before[..3]);
        Assert.Equal(before, await _folder.Values(target, result.Output!.Path, queries));
        await Assert.ThrowsAnyAsync<Exception>(() => _folder.Sql(target, result.Output.Path, "insert into t values (6, 'sin(2)');"));
    }

    /// <summary>Dialect 1 takes no names in quotes and no BIGINT, so the replacements were refused there.</summary>
    [Theory]
    [InlineData("4.0"), InlineData("5.0")]
    public async Task Library_functions_are_replaced_in_dialect_1_too(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            declare external function lpad cstring(80), integer, cstring(1) returns cstring(80) free_it entry_point 'IB_UDF_lpad' module_name 'ib_udf';
            declare external function div integer, integer returns double precision by value entry_point 'IB_UDF_div' module_name 'ib_udf';
            declare external function dpower double precision by descriptor, double precision by descriptor, double precision by descriptor returns parameter 3 entry_point 'power' module_name 'fbudf';
            declare external function addmonth timestamp, integer returns timestamp entry_point 'addMonth' module_name 'fbudf';
            create table t (id integer not null primary key, code computed by (lpad(id, 6, '0')), half computed by (div(id, 2)), cube computed by (dpower(-id, 3)), due computed by (addmonth('31-JAN-2024', id)));
            insert into t (id) values (13);
            """, create: "default character set win1252", dialect: 1);
        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.DoesNotContain(result.Problems, problem => problem.Title.Contains("could not adapt") || problem.Title.Contains("cannot be edited"));
        Assert.Equal(["1", "000013", "6", "-2197", "2025-02-28"], (await _folder.Values(target, result.Output!.Path,
            ["select mon$sql_dialect from mon$database", "select code from t", "select cast(half as integer) from t", "select cast(cube as integer) from t", "select substring(cast(due as varchar(30)) from 1 for 10) from t"])).Select(value => value.Trim()));
    }

    [Fact]
    public async Task Permissions_on_library_functions_from_3_0_are_understood()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("3.0", source, """
            declare external function sin double precision returns double precision by value entry_point 'IB_UDF_sin' module_name 'ib_udf';
            declare external function abs double precision returns double precision by value entry_point 'IB_UDF_abs' module_name 'ib_udf';
            grant execute on function abs to joe;
            create table t (id integer not null primary key, x double precision, s computed by (sin(x)));
            insert into t values (1, 1.5);
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal("1", await _folder.Value("5.0", result.Output!.Path, "select count(*) from rdb$user_privileges where rdb$user = 'JOE' and rdb$relation_name = 'ABS'"));
    }

    [Fact]
    public async Task Firebird_3_still_has_the_old_libraries()
    {
        var result = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb20-udf"), "3.0"));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Empty(result.Repairs);
    }

    [Theory]
    [InlineData("3.0"), InlineData("4.0"), InlineData("5.0")]
    public async Task Code_that_can_no_longer_be_edited_is_named(string target)
    {
        var result = await _folder.Check(_folder.Options(_folder.Fixture("fb20-reserved"), target));

        Assert.False(result.IsBlocked);
        var code = Assert.Single(result.Problems, problem => problem.Title.Contains("cannot be edited"));
        Assert.Equal(["check CK_OVER", "procedure P_OVER", "trigger TR_BOOL", "view V_OFFSET"], code.Items.Select(item => item.Split(':')[0].Split(" on ")[0]).Order());
        Assert.All(code.Items, item => Assert.DoesNotContain("FU$", item));
        var names = Assert.Single(result.Problems, problem => problem.Title.Contains("reserved word"));
        Assert.Equal(["column T.BOOLEAN", "column T.OFFSET", "column T.OVER"], names.Items.Order());
    }

    [Theory]
    [InlineData("3.0"), InlineData("4.0"), InlineData("5.0")]
    public async Task Columns_that_need_a_missing_library_can_be_emptied_and_brought_back(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, SizeOf + """
            create table t (id integer not null primary key, v varchar(20), "Its size" computed by (size_of(v)), twice computed by (cast(size_of(v) * 2 as numeric(9, 2))), plus computed by (id + 1));
            create table plain (id integer);
            create view w as select id, "Its size" as n from t;
            set term ^; create procedure p returns (n integer) as begin for select "Its size" from t into :n do suspend; end^ set term ;^
            insert into t (id, v) values (1, 'abc'); insert into t (id, v) values (2, null);
            insert into plain values (1);
            commit;
            alter external function size_of module_name 'vendor';
            """, create: "default character set utf8");
        var hash = TestFolder.Hash(source);
        var refused = await _folder.Check(_folder.Options(source, target));
        Assert.True(refused.NeedsOnlyEmptyColumns);
        Assert.Contains("--empty-library-columns", Assert.Single(refused.Problems, problem => problem.Kind == ProblemKind.Blocks).Advice);

        var result = await _folder.Upgrade(_folder.Options(source, target) with { EmptyLibraryColumns = true });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(3, result.Rows);
        Assert.Equal(hash, TestFolder.Hash(source));
        var commands = Assert.Single(result.Problems, problem => problem.Title == "2 columns are empty in the new database, as you asked").Items;
        Assert.Equal(["ALTER TABLE \"T\" ALTER \"Its size\" COMPUTED BY (size_of(v));", "ALTER TABLE \"T\" ALTER \"TWICE\" COMPUTED BY (cast(size_of(v) * 2 as numeric(9, 2)));"], commands.Order(StringComparer.Ordinal));
        string[] queries = ["select list(coalesce(\"Its size\", '-') || '/' || coalesce(twice, '-') || '/' || plus) from t", "select list(coalesce(n, '-')) from w", "select list(coalesce(n, '-')) from p"];
        Assert.Equal(["-/-/2,-/-/3", "-,-", "-,-"], await _folder.Values(target, result.Output!.Path, queries.Select(query => query.Replace("select list(", "select cast(list(").Replace(") from", ") as varchar(100)) from"))));
        if (target != "3.0") return;

        // As if the library was installed there.
        await _folder.Sql(target, result.Output.Path, $"alter external function size_of module_name 'ib_udf'; commit;\n{string.Join("\n", commands)}");
        Assert.Equal(["3/6.00/2,0/0.00/3", "3,0", "3,0"], await _folder.Values(target, result.Output.Path, queries.Select(query => query.Replace("select list(", "select cast(list(").Replace(") from", ") as varchar(100)) from"))));
    }

    /// <summary>A replacement would call itself, for ever. By its usual name, DPOWER, it is replaced.</summary>
    [Fact]
    public async Task A_library_function_that_took_the_name_POWER_is_not_replaced()
    {
        const string number = "double precision by descriptor";
        await _folder.Sql("2.5", _folder.File("source.fdb"), $"""
            declare external function power {number}, {number}, {number} returns parameter 3 entry_point 'power' module_name 'fbudf';
            create table t (id integer not null primary key, f computed by (power(id, 3)));
            """, create: "");

        var result = await _folder.Check(_folder.Options(_folder.File("source.fdb")));

        Assert.True(result.IsBlocked);
        Assert.Equal(["T.F calls POWER (fbudf)"], result.Problems.Where(problem => problem.Kind == ProblemKind.Blocks).SelectMany(problem => problem.Items));
    }

    /// <summary>Then 4.0 itself cannot even read the table any more.</summary>
    [Fact]
    public async Task A_file_of_4_0_can_hold_what_only_5_0_understands()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("4.0", source, "create table t (id integer not null primary key); insert into t values (65);", create: "");
        await _folder.Sql("5.0", source, "alter table t add c computed by (unicode_char(id));");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal("4.0", result.SourceVersion);
        Assert.Equal("A", await _folder.Value("5.0", result.Output!.Path, "select trim(c) from t"));
    }

    /// <summary>
    /// Firebird 5.0 has a list of its words. All that the old version still takes as a name, and 5.0 does not, are used as every
    /// kind of name. From 4.0 there is only RDB$RESET_CONTEXT.
    /// </summary>
    [Theory]
    [InlineData("2.5", 45), InlineData("3.0", 15)]
    public async Task Every_word_that_became_reserved_still_works_as_a_name(string engine, int least)
    {
        await _folder.Sql("5.0", _folder.File("words.fdb"), "", create: "");
        var words = (await _folder.Value("5.0", _folder.File("words.fdb"), "select cast(list(trim(rdb$keyword_name)) as varchar(20000)) from rdb$keywords where rdb$keyword_reserved and rdb$keyword_name similar to '[A-Z][A-Z0-9_$]*'")).Split(',');
        async Task<string[]> Free(string version)
        {
            var file = _folder.File($"free{version}.fdb");
            await _folder.Sql(version, file, $"""
                create table words (w varchar(31)); commit;
                {string.Join("\n", words.Select(word => $"insert into words values ('{word}');"))}
                set term ^;
                create procedure free returns (w varchar(31)) as declare x integer; begin
                  for select w from words into :w do begin x = 0; begin execute statement 'select ' || w || ' from (select 1 from rdb$database) as t(' || w || ')' into :x; when any do x = 0; end if (x = 1) then suspend; end end^
                set term ;^
                """, create: "default character set utf8");
            return (await _folder.Value(version, file, "select cast(list(w) as varchar(8000)) from free")).Split(',');
        }
        var free = (await Free(engine)).Except(await Free("5.0")).Order(StringComparer.Ordinal).ToList();
        Assert.True(free.Count >= least, $"{free.Count}: {string.Join(" ", free)}");

        // A table and a procedure cannot have the same name, so each word is one of them.
        string Table(int i) => i % 2 == 0 ? free[i] : $"T_{i}";
        string Procedure(int i) => i % 2 == 0 ? $"P_{i}" : free[i];
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, "set autoddl on;\n" + string.Join("\n", free.Select((word, i) => $"""
            create table {Table(i)} (id integer not null primary key, {word} varchar(20), constraint c_{i} check ({word} <> 'no')); create index i_{i} on {Table(i)} ({word});
            create sequence {word}; set generator {word} to {i + 5}; create exception {word} 'text'; create role {word};
            create view v_{i} ({word}) as select {Table(i)}.{word} from {Table(i)};
            set term ^;
            create procedure {Procedure(i)} ({word} varchar(20)) returns (r varchar(20)) as declare x varchar(20); begin for select {word} from {Table(i)} where {word} = :{word} into :x do begin r = x; suspend; end if (gen_id({word}, 0) < 0) then exception {word}; end^
            create trigger {word} for {Table(i)} before insert as begin if (new.{word} is null) then new.{word} = 'word {i}'; end^
            set term ;^
            grant select on {Table(i)} to {word}; commit; insert into {Table(i)} (id) values ({i}); commit;
            """)), create: "default character set utf8");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        var named = Assert.Single(result.Problems, problem => problem.Title.Contains("reserved word")).Items.Order(StringComparer.Ordinal);
        Assert.Equal(free.SelectMany((word, i) => new[] { i % 2 == 0 ? $"table {word}" : $"procedure {word}", $"column {Table(i)}.{word}", $"column V_{i}.{word}", $"generator {word}" }).Order(StringComparer.Ordinal), named);
        // They run, and not only compare.
        var answers = await _folder.Values("5.0", result.Output!.Path, free.SelectMany((word, i) => new[] { $"select r from \"{Procedure(i)}\"('word {i}')", $"select cast(gen_id(\"{word}\", 0) as varchar(20)) from rdb$database" }));
        Assert.Equal(free.SelectMany((_, i) => new[] { $"word {i}", $"{i + 5}" }), answers);
    }

    [Fact]
    public async Task Clean_code_gives_no_false_alarm()
    {
        foreach (var fixture in new[] { "fb20-clean", "fb20-dialect1" })
        {
            var result = await _folder.Check(_folder.Options(_folder.Fixture(fixture)));
            Assert.Equal("", string.Join("\n", result.Problems.Where(problem => problem.Title.Contains("code") || problem.Title.Contains("reserved")).SelectMany(problem => problem.Items)));
        }
    }

    [Fact]
    public async Task Firebirds_own_sample_has_code_that_newer_versions_refuse()
    {
        var result = await _folder.Check(_folder.Options(_folder.Fixture("fb21-employee")));

        var code = Assert.Single(result.Problems, problem => problem.Title.Contains("cannot be edited"));
        Assert.Equal(3, code.Items.Count);
        Assert.All(code.Items, item => Assert.EndsWith(": SUSPEND could not be used without RETURNS clause in PROCEDURE or EXECUTE BLOCK", item));
    }

    [Fact]
    public async Task Empty_values_where_none_are_allowed_name_the_rows()
    {
        var result = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb20-nulls")));

        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Contains("T.MUST", problem.Title);
        Assert.Equal(["ID = 1", "ID = 2"], problem.Items);
        Assert.Null(result.Output);
    }

    /// <summary>Changes the KEYVALUE1 that is stored right before a mark, and leaves the index as it was.</summary>
    private static void PatchKeyBefore(string file, string mark)
    {
        var bytes = File.ReadAllBytes(file);
        var at = bytes.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(mark));
        var key = bytes.AsSpan(0, at).LastIndexOf("KEYVALUE"u8);
        Assert.InRange(at - key, 1, 20);
        bytes[key + 8] = (byte)'2';
        File.WriteAllBytes(file, bytes);
    }

    [Theory]
    [InlineData("2.5", "3.0"), InlineData("2.5", "5.0"), InlineData("4.0", "5.0")]
    public async Task Rows_that_break_a_key_are_found_before_the_work_starts(string engine, string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, """
            create table "Padre" (code varchar(12) character set utf8 not null, part numeric(9,2) not null, mark varchar(12), constraint pk primary key (code, part));
            create table child (id integer not null primary key, code varchar(12) character set utf8, mark varchar(12), part numeric(9,2), foreign key (code, part) references "Padre");
            create table loose (a integer, b integer, constraint u unique (a, b));
            insert into "Padre" values ('KEYVALUE1', 1.5, 'FIRSTMARK'); insert into "Padre" values ('KEYVALUE2', 1.5, 'SECONDMARK');
            insert into child values (1, 'KEYVALUE1', 'GOODCHILD', 1.5); insert into child values (2, 'KEYVALUE3', 'NOPARTCHILD', null); insert into child values (3, null, 'NOCODECHILD', 9);
            insert into loose values (null, null); insert into loose values (null, null); insert into loose values (1, null); insert into loose values (2, null);
            """, create: "");
        Assert.DoesNotContain((await _folder.Check(_folder.Options(source, target))).Problems, problem => problem.Kind == ProblemKind.Blocks);

        // Both rows of the first table have the same key now, and the row of the second points to nothing.
        PatchKeyBefore(source, "FIRSTMARK");
        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.Null(result.Output);
        var problems = result.Problems.Where(problem => problem.Kind == ProblemKind.Blocks).ToList();
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, problem => problem.Title.Contains("Padre has several rows with the same CODE, PART") && problem.Items.Single() == "CODE = KEYVALUE2, PART = 1.50: 2 rows");
        Assert.Contains(problems, problem => problem.Title.Contains("CHILD has rows whose CODE, PART does not exist in Padre") && problem.Items.Single() == "CODE = KEYVALUE1, PART = 1.50: 1 row");
    }

    [Fact]
    public async Task Transactions_in_limbo_are_explained()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table t (id integer, tx integer); commit; insert into t values (1, current_transaction); commit; insert into t values (2, current_transaction);", create: "page_size 4096");
        var transaction = int.Parse(await _folder.Value("2.5", source, "select tx from t where id = 2"));
        var bytes = await File.ReadAllBytesAsync(source, TestFolder.Cancel);
        // In the header, the oldest transactions that are not finished; on the page of transactions (type 3), two bits each.
        BitConverter.TryWriteBytes(bytes.AsSpan(28), transaction - 1);
        BitConverter.TryWriteBytes(bytes.AsSpan(32), transaction + 1);
        var states = Enumerable.Range(0, bytes.Length / 4096).First(page => bytes[page * 4096] == 3) * 4096 + 20;
        ref var state = ref bytes[states + transaction / 4];
        state = (byte)(state & ~(3 << transaction % 4 * 2) | 1 << transaction % 4 * 2);
        await File.WriteAllBytesAsync(source, bytes, TestFolder.Cancel);

        var result = await _folder.Upgrade(_folder.Options(source));

        var problem = Assert.Single(result.Problems);
        Assert.Equal((ProblemKind.Blocks, $"transaction {transaction}"), (problem.Kind, problem.Items.Single()));
        Assert.Contains("gfix -list", problem.Advice);
        var verify = await Assert.ThrowsAsync<UserException>(() => Verifier.Run(Location.Parse(source), Location.Parse(source), _folder.Options(source), _folder, TestFolder.Cancel));
        Assert.Contains("never finished", verify.Message);
    }

    [Theory]
    [InlineData("5.0"), InlineData("3.0")]
    public async Task Malformed_Asian_text_is_found_before_the_restore(string target)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table t (id integer not null primary key, a varchar(20) character set sjis_0208); insert into t values (1, 'fine'); insert into t values (2, 'WXYZWXYZ');", create: "");
        Patch(source, "WXYZWXYZ"u8, "WX\u00FFZWX\u00FFZ");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        var problem = Assert.Single(result.Problems, problem => problem.Items.Contains("T.A: ID = 2"));
        Assert.Equal(target == "3.0" ? ProblemKind.Attention : ProblemKind.Blocks, problem.Kind);
        Assert.Equal(target == "3.0", result.Verified); // 3.0 still takes it
    }

    /// <summary>The engine of 5.0 reads the 4.0 file, and does not take this name on its own.</summary>
    [Fact]
    public async Task A_rule_that_cannot_be_tried_says_nothing_about_the_rows()
    {
        var source = _folder.File("rule.fdb");
        await _folder.Sql("4.0", source, "create table t (id integer not null primary key, rdb$reset_context integer, check (rdb$reset_context > 0)); commit; insert into t values (1, 1);", create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Single(result.Problems, problem => problem.Title == "1 rule could not be tried on the rows" && problem.Kind == ProblemKind.Attention);
        Assert.DoesNotContain(result.Problems, problem => problem.Title.Contains("break the rule"));
    }

    /// <summary>The rule was written down from what the engine does, so ask the engine about every pair of bytes.</summary>
    [Theory]
    [InlineData("SJIS_0208", 5), InlineData("EUCJ_0208", 6), InlineData("KSC_5601", 44), InlineData("BIG_5", 56), InlineData("GB_2312", 57)]
    public async Task The_rule_for_Asian_text_is_the_one_of_the_engine(string charset, int number)
    {
        var database = _folder.File("empty.fdb");
        await _folder.Sql("5.0", database, "", create: "");
        string Query(int from) => $"""
            execute block returns (r varchar(255)) as declare i integer = {from}; declare j integer; declare b varchar(2) character set octets; declare t varchar(8) character set {charset}; begin
            while (i < {from + 64}) do begin r = ''; j = 1; while (j < 256) do begin b = ascii_char(i) || ascii_char(j);
            begin t = cast(b as varchar(8) character set octets); r = r || '1'; when any do r = r || '0'; end j = j + 1; end suspend; i = i + 1; end end
            """;

        var answers = await _folder.Values("5.0", database, [$"select rdb$character_set_id from rdb$character_sets where rdb$character_set_name = '{charset}'", Query(128), Query(192)]);

        Assert.Equal(number.ToString(), answers[0]);
        for (var first = 128; first < 256; first++)
            Assert.Equal(answers[first - 127], string.Concat(Enumerable.Range(1, 255).Select(second => TextRepair.IsValidAsian(number, [(byte)first, (byte)second]) ? '1' : '0')));
        Assert.False(TextRepair.IsValidAsian(number, [(byte)'a', 0x81]));
    }

    [Fact]
    public async Task Routines_outside_the_database_are_reported()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("4.0", source, """
            create function f_ext (a integer, b integer) returns double precision external name 'udf_compat!UC_div' engine udr;
            create function f_own (a integer, b integer) returns double precision external name 'udf_compat!UC_div' engine udr;
            create view v as select f_ext(7, 2) x from rdb$database;
            declare filter my_filter input_type -1 output_type -2 entry_point 'pack' module_name 'packer';
            """, create: "");
        Patch(source, "udf_compat!UC_div"u8, "acmevendor!UC_div");

        var problem = Assert.Single((await _folder.Check(_folder.Options(source))).Problems, problem => problem.Title.Contains("outside the database"));

        Assert.Contains("function F_EXT (UDR: acmevendor!UC_div)", problem.Items);
        Assert.Contains("blob filter MY_FILTER (packer)", problem.Items);
    }

    [Fact]
    public async Task Many_wrong_texts_are_corrected_while_they_are_read()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table t (id integer not null primary key, name varchar(20) character set utf8, wide varchar(200)); create index ix on t (name);
            set term ^; execute block as declare i integer = 0; begin while (i < 20000) do begin i = i + 1; insert into t values (:i, 'ESPANAXY', rpad('', mod(:i, 200), 'x')); end end^ set term ;^
            """, create: "");
        Patch(source, "ESPANAXY"u8, "ESPA\u00D1AXY");

        var result = await _folder.Upgrade(_folder.Options(source) with { DataCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Repairs, repair => repair.StartsWith("20,000 texts"));
        Assert.Equal("20000", await _folder.Value("5.0", result.Output!.Path, "select count(*) from t where name = _utf8 x'45535041C391415859'"));
    }

    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task Rows_that_break_a_calculated_key_are_found_before_the_work_starts(string engine)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, "create table t (id integer not null primary key, code varchar(20)); create unique index ux_code on t computed by (upper(code)); insert into t values (1, 'CODEX-ONE'); insert into t values (2, 'CODEX-TWO'); insert into t values (3, null); insert into t values (4, null);", create: "");
        Assert.DoesNotContain((await _folder.Check(_folder.Options(source))).Problems, problem => problem.Kind == ProblemKind.Blocks);
        Patch(source, "CODEX-TWO"u8, "CODEX-ONE");

        var problem = Assert.Single((await _folder.Upgrade(_folder.Options(source))).Problems);

        Assert.Equal((ProblemKind.Blocks, "T has several rows with the same (upper(code)), which must be unique"), (problem.Kind, problem.Title));
        Assert.Equal("(upper(code)) = CODEX-ONE: 2 rows", Assert.Single(problem.Items));
    }

    [Fact]
    public async Task Rows_that_break_a_unique_key_are_never_reported_as_identical()
    {
        var source = _folder.File("source.fdb");
        // The source of the index makes no sense, so it cannot be looked at beforehand.
        await _folder.Sql("2.5", source, "create table t (id integer not null primary key, code varchar(20)); create unique index ux_code on t computed by (upper(code)); insert into t values (1, 'CODEX-ONE'); insert into t values (2, 'CODEX-TWO');", create: "");
        Patch(source, "(upper(code))"u8, "(apper(code))");
        Patch(source, "CODEX-TWO"u8, "CODEX-ONE");

        var result = await _folder.Upgrade(_folder.Options(source), isForeseen: false);

        Assert.False(result.Verified);
        Assert.Contains(result.Problems, problem => problem.Items.Any(item => item.Contains("UX_CODE")));
        Assert.False(File.Exists(_folder.File("source.fb50.fdb")));
        Assert.True(File.Exists(_folder.File("source.fb50.not-identical.fdb")));
    }

    [Fact]
    public async Task Views_are_opened_and_compared_but_cannot_change_the_result()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create generator g; set generator g to 5; create table t (id integer not null primary key, name varchar(20), n numeric(15,2), d double precision);
            declare external function strlen cstring(32767) returns integer by value entry_point 'IB_UDF_strlen' module_name 'ib_udf';
            insert into t values (1, 'one', 10.25, 0.1); insert into t values (2, null, 20.5, 0.2); insert into t values (3, 'three', 1, 0.3);
            create view same (cnt, total, average, dsum, txt) as select count(*), sum(n), avg(n), sum(d), max(name || 'x') from t;
            declare external function sin double precision returns double precision by value entry_point 'IB_UDF_sin' module_name 'ib_udf';
            create view length (l) as select strlen(name) from t;
            create view sine (s) as select sin(char_length(name)) from t;
            create view next_number (n) as select gen_id(g, 1) from rdb$database;
            create view what_time (t) as select current_timestamp from rdb$database;
            create view tables (name) as select rdb$relation_name from rdb$relations;
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        var views = result.Differences.Where(difference => difference.What.StartsWith("View ")).ToDictionary(difference => difference.What[5..]);
        // The built-in function gives NULL for NULL, which is said beforehand, and here is where it shows.
        Assert.Equal(["NEXT_NUMBER", "SINE"], views.Keys.Order());
        Assert.Equal(Severity.Warning, views["SINE"].Severity);
        Assert.Contains(result.Problems, problem => problem.Advice.Contains("SIN gives NULL"));
        Assert.Equal(Severity.Note, views["NEXT_NUMBER"].Severity);
        Assert.Equal("5", await _folder.Value("5.0", result.Output!.Path, "select gen_id(g, 0) from rdb$database"));
        Assert.False(HeaderPage.Read(result.Output.Path).ReadOnly);
    }

    /// <summary>The same in the old Firebird: whoever reads that column there gets the error too.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("4.0")]
    public async Task A_formula_that_fails_for_a_row_is_no_obstacle(string engine)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, "create table t (id integer not null primary key, part integer, share computed by (100 / part)); insert into t (id, part) values (1, 4); insert into t (id, part) values (2, 0);", create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        var note = Assert.Single(result.Differences, difference => difference.What == "Computed columns of T");
        Assert.Equal(Severity.Note, note.Severity);
        Assert.Contains("could not be calculated before the upgrade either", note.Detail);
        Assert.Equal("25", await _folder.Value("5.0", result.Output!.Path, "select share from t where id = 1"));
    }

    [Fact]
    public async Task A_view_that_takes_for_ever_does_not_hold_up_the_upgrade()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table t (id integer); create table fast (id integer);
            set term ^; execute block as declare i integer = 0; begin while (i < 20000) do begin insert into t values (:i); i = i + 1; end end^ set term ;^
            create view slow (n) as select count(*) from t a, t b, t c;
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Differences, difference => difference is { What: "View SLOW", Severity: Severity.Note } && difference.Detail.Contains("too long"));
    }

    [Theory]
    [InlineData(3), InlineData(1)]
    public async Task Rows_that_break_a_rule_are_listed_and_kept(int dialect)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create domain flag as char(1); create domain positive as integer;
            create table t (id integer not null primary key, price integer, is_value flag, amount positive);
            insert into t values (1, 5, 'T', 1); insert into t values (2, -5, 'x', 1); insert into t values (3, null, 'F', -1); insert into t values (4, -6, null, null);
            commit;
            alter table t add constraint ck_price check (price > 0 /* not free */);
            alter table t add constraint ck_ok check (price < 1000 or price in (select id from t));
            alter domain flag add constraint check (value in ('T', 'F', 'VALUE') -- the value
            ); alter domain positive add constraint check (value > 0);
            """, create: "", dialect: dialect);

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        var broken = result.Problems.Where(problem => problem.Title.StartsWith("T has rows that break the rule")).ToList();
        Assert.Equal(3, broken.Count);
        Assert.Equal(["ID = 2", "ID = 4"], broken.Single(problem => problem.Title.Contains("price > 0")).Items);
        Assert.Equal(["ID = 2"], broken.Single(problem => problem.Title.Contains("of IS_VALUE")).Items);
        Assert.Equal(["ID = 3"], broken.Single(problem => problem.Title.Contains("of AMOUNT")).Items);
    }

    [Fact]
    public async Task Accents_without_a_character_set_and_time_as_text_are_mentioned()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table t (id integer, plain varchar(20) character set none, ascii varchar(20) character set none, raw varchar(20) character set octets, changed timestamp);
            insert into t values (1, 'España', 'Spain', 'España', null); insert into t values (2, 'France', 'France', 'France', null);
            set term ^;
            create trigger t_bi for t before insert as begin new.changed = current_timestamp; end^
            create procedure p returns (x varchar(24)) as begin x = cast(current_timestamp as varchar(24)); suspend; end^
            create procedure q returns (x varchar(80)) as begin x = 'at ' || current_timestamp(0); suspend; end^
            set term ;^
            """, create: "");

        var problems = (await _folder.Check(_folder.Options(source))).Problems;

        Assert.Equal(["T.PLAIN: 1 row"], problems.Single(problem => problem.Title.Contains("without saying in which character set")).Items);
        Assert.Equal(["procedure P", "procedure Q"], problems.Single(problem => problem.Title.Contains("out of the current time")).Items);
        Assert.DoesNotContain((await _folder.Check(_folder.Options(source, "3.0"))).Problems, problem => problem.Title.Contains("current time"));
    }

    [Fact]
    public async Task External_tables_are_reported()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table log external file 'C:\\log.txt' (line char(10)); create table t (id integer);", create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Problems, problem => problem.Items.Contains(@"LOG: C:\LOG.TXT", StringComparer.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task Every_damaged_table_is_named_and_stops_the_upgrade(string version)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(version, source, """
            create table broken_rows (id integer, name varchar(200)); create table broken_blob (id integer, note blob); create table healthy (id integer);
            commit;
            insert into broken_rows values (1, 'FINDTHISROW');
            insert into broken_blob values (1, 'FINDTHISBLOB' || rpad('', 6000, 'x'));
            insert into healthy values (1);
            """, create: "page_size 4096");
        var bytes = await File.ReadAllBytesAsync(source, TestFolder.Cancel);
        foreach (var text in new[] { "FINDTHISROW", "FINDTHISBLOB" })
            bytes.AsSpan(bytes.AsSpan().LastIndexOf(Encoding.ASCII.GetBytes(text)) / 4096 * 4096, 4096).Fill(0xEE);
        await File.WriteAllBytesAsync(source, bytes, TestFolder.Cancel);

        var result = await _folder.Upgrade(_folder.Options(source));

        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Equal(["BROKEN_BLOB", "BROKEN_ROWS"], problem.Items.Select(item => item.Split(':')[0]));
        Assert.Null(result.Output);
        Assert.Equal(["source.fdb"], _folder.Contents.Select(name => name.ToLowerInvariant()));
        var error = await Assert.ThrowsAsync<UserException>(() => Verifier.Run(Location.Parse(source), Location.Parse(source), _folder.Options(source), _folder, TestFolder.Cancel));
        Assert.Contains("2 tables", error.Message);
    }

    /// <summary>Firebird 1.x and 2.0 store the result of any sum with dates. The later ones refuse to read it, their gbak too.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task Dates_that_no_calendar_has_are_found_and_not_called_damage(string version)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(version, source, """
            create table visits (id integer, seen timestamp, born date, mark integer);
            commit;
            insert into visits values (1, '2001-02-03 04:05:06', '2001-02-04', 123456789);
            insert into visits values (2, '0001-01-01 00:00:00', '9999-12-31', 5);
            insert into visits values (3, '9999-12-31 23:59:59.9999', '0001-01-01', 6);
            """, create: "");
        // Days since 17 November 1858, and what follows them in the row.
        Patch(source, [.. BitConverter.GetBytes(51943), .. BitConverter.GetBytes(147060000)], Encoding.Latin1.GetString(BitConverter.GetBytes(4000000)));
        Patch(source, [.. BitConverter.GetBytes(51944), .. BitConverter.GetBytes(123456789)], Encoding.Latin1.GetString(BitConverter.GetBytes(-700000)));

        var result = await _folder.Upgrade(_folder.Options(source));

        var problem = Assert.Single(result.Problems, problem => problem.Kind == ProblemKind.Blocks);
        Assert.Equal(("1 table has dates outside the years 1 to 9999", "VISITS: BORN in 1 row, SEEN in 1 row"), (problem.Title, Assert.Single(problem.Items)));
        Assert.DoesNotContain("damaged", problem.Advice);
        Assert.Null(result.Output);
    }

    internal static void Patch(string file, ReadOnlySpan<byte> find, string latin1)
    {
        var bytes = File.ReadAllBytes(file);
        var at = bytes.AsSpan().IndexOf(find);
        Assert.True(at > 0);
        for (var next = 0; next >= 0; next = bytes.AsSpan(at).IndexOf(find), at += Math.Max(next, 0))
            System.Text.Encoding.Latin1.GetBytes(latin1).CopyTo(bytes, at);
        File.WriteAllBytes(file, bytes);
    }

    /// <summary>What 2.5 took and a later version refuses. gbak brings the compiled code, so it all runs, until someone edits it.</summary>
    [Fact]
    public async Task Code_in_a_syntax_that_the_new_version_dropped_is_named()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, """
            create table t (id integer not null primary key, n integer);
            create view tomorrow (o) as select date 'TOMORROW' from rdb$database;
            create view fine (a, b) as select 0xFF, cast('TODAY' as date) - current_date from rdb$database;
            set term ^;
            create procedure moment returns (o timestamp) as begin o = timestamp 'NOW'; suspend; end^
            create procedure word returns (o integer) as declare offset integer; begin offset = 1; o = offset; suspend; end^
            create procedure good returns (o integer) as begin for select n from t where n ~= 1 and n !< 1 plan (t natural) into o do suspend; end^
            set term ;^
            """, create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        var problem = Assert.Single(result.Problems, problem => problem.Title == "3 pieces of code will run, but cannot be edited until corrected");
        Assert.Equal(["procedure MOMENT", "procedure WORD", "view TOMORROW"], problem.Items.Select(item => item[..item.IndexOf(':')]).Order(StringComparer.Ordinal));
        Assert.Contains("CURRENT_TIMESTAMP", problem.Advice);
        Assert.Contains("double quotes", problem.Advice);
        Assert.Equal("1", await _folder.Value("5.0", result.Output!.Path, "select o from word"));
    }
}
