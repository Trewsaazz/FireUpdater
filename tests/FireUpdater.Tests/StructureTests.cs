namespace FireUpdater.Tests;

/// <summary>What a database holds besides its rows, asked from Firebird itself and not only from our own comparison.</summary>
public sealed class StructureTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData("2.5", "3.0"), InlineData("2.5", "5.0"), InlineData("3.0", "5.0"), InlineData("4.0", "5.0")]
    public async Task Every_permission_of_every_holder_arrives(string engine, string target)
    {
        var (since3, since4) = (engine is "3.0" or "4.0", engine is "4.0");
        var source = _folder.File("rights.fdb");
        await _folder.Sql(engine, source, $"""
            create table t (id integer not null primary key, "Straße" varchar(10), c integer);
            create view v as select id, c from t;
            create role boss; create role "Jefe de Área";
            create sequence s; create exception e 'x';
            set term ^;
            create procedure p as declare n integer; begin select count(*) from t into n; end^
            create procedure q as begin execute procedure p; end^
            create trigger tr for t before insert as begin execute procedure p; end^
            {(since3 ? "create function f returns integer as begin return 1; end^ create package k as begin procedure i; end^ create package body k as begin procedure i as begin end end^" : "")}
            set term ;^
            commit;
            grant select on t to joe;
            grant insert, delete on t to joe with grant option;
            grant update (c), references (id) on t to joe;
            grant update ("Straße") on t to "Jefe de Área" with grant option;
            grant all on v to boss;
            grant select on v to public;
            grant all on t to procedure p; grant select on t to view v; grant insert on t to trigger tr; grant execute on procedure p to procedure q;
            grant execute on procedure p to trigger tr; grant execute on procedure p to boss with grant option; grant execute on procedure q to "Joe Público";
            grant boss to joe; grant boss to mary with admin option; grant "Jefe de Área" to "Joe Público";
            {(since3 ? """
                grant usage on sequence s to joe; grant usage on exception e to mary with grant option; grant usage on exception e to procedure p;
                grant execute on function f to boss; grant execute on package k to joe; grant execute on function f to package k; grant select on t to function f;
                grant create table to joe; grant alter any procedure to boss with grant option; grant drop any view to role boss; grant alter database to mary;
                """ : "")}
            {(since4 ? """
                create role reader set system privileges to read_raw_pages, select_any_object_in_database; create role inner_role;
                grant default boss to paula; grant inner_role to role boss; grant select on t to system privilege read_raw_pages;
                """ : "")}
            commit;
            """, create: "default character set utf8");

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        // Without the holders that 3.0 and 4.0 add to all of a database, and without the new numbers of 4.0 for kinds of objects.
        var rights = Bytes("""
            from rdb$user_privileges where rdb$user in ('JOE', 'MARY', 'PAULA', 'BOSS', 'P', 'Q', 'TR', 'V', 'F', 'K', 'INNER_ROLE', 'READ_RAW_PAGES')
                or rdb$user = _utf8 'Jefe de Área' or upper(rdb$user) starting with 'JOE ' or rdb$user = 'PUBLIC' and rdb$relation_name = 'V'
            """);
        string[] queries = [$"select count(*) {rights}", $"""
            select cast(sum(mod(hash(trim(rdb$user) || '|' || trim(rdb$privilege) || '|' || coalesce(rdb$grant_option, 0) || '|' || trim(rdb$relation_name) || '|' || coalesce(trim(rdb$field_name), '')
                || '|' || rdb$user_type || '|' || case when rdb$relation_name starting with 'SQL$' then 0 else rdb$object_type end || '|' || trim(rdb$grantor)), 1000000007)) as varchar(60)) {rights}
            """, .. !since4 ? Array.Empty<string>() : ["select cast(hash(rdb$system_privileges) as varchar(40)) from rdb$roles where rdb$role_name = 'READER'"]];
        var before = await _folder.Values(engine, source, queries);
        Assert.InRange(int.Parse(before[0]), since3 ? 37 : 26, 60);
        Assert.Equal(before, await _folder.Values(target, result.Output!.Path, queries));

    }

    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task The_settings_of_a_database_arrive(string engine)
    {
        var source = _folder.File("settings.fdb");
        await _folder.Sql(engine, source, $"""
            create table t (id integer); insert into t values (1); comment on database is 'Contabilidad, año 2024';
            {(engine == "2.5" ? "" : "alter database set linger to 30;")}
            {(engine == "4.0" ? "alter database include all to publication; alter database enable publication;" : "")}
            """, create: "page_size 16384 default character set win1252 collation win_ptbr");
        string[][] settings = [["-housekeeping", "1234"], ["-buffers", "777"], ["-write", "async"], ["-use", "full"], .. engine != "4.0" ? Array.Empty<string[]>() : [["-replica", "read_write"]]];
        foreach (var setting in settings)
        {
            var set = await Tool.Run(new Engine(engine), "gfix", [.. setting, source], _folder.Path, "SYSDBA", null, null, TestFolder.Cancel);
            Assert.True(set.ExitCode == 0, string.Join('\n', set.Output));
        }

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        string[] queries = ["select mon$sweep_interval || ' ' || mon$page_buffers || ' ' || mon$forced_writes || ' ' || mon$reserve_space || ' ' || mon$page_size || ' ' || mon$sql_dialect from mon$database",
            "select trim(rdb$character_set_name) || cast(rdb$description as varchar(100)) from rdb$database",
            "select trim(rdb$default_collate_name) from rdb$character_sets where rdb$character_set_name = 'WIN1252'", .. engine == "2.5" ? Array.Empty<string>() : ["select rdb$linger from rdb$database"],
            .. engine != "4.0" ? Array.Empty<string>() : ["select mon$replica_mode || ' ' || rdb$active_flag || ' ' || rdb$auto_enable from mon$database, rdb$publications"]];
        var before = await _folder.Values(engine, source, queries);
        Assert.Equal("1234 777 0 0 16384 3", before[0]);
        Assert.Equal(before, await _folder.Values("5.0", result.Output!.Path, queries));
        if (engine != "4.0") return;

        Assert.Equal("2 1 1", before[^1]);
        await _folder.Sql("5.0", result.Output.Path, "alter database disable publication;");
        var differences = await Verifier.Run(Location.Parse(source), result.Output, _folder.Options(source), _folder, TestFolder.Cancel);
        Assert.Contains(differences, difference => difference.Severity == Severity.Error && difference.What.StartsWith("Replication"));
    }

    /// <summary>The connection of <see cref="TestFolder.Values"/> has no character set, and takes a statement byte by byte.</summary>
    private static string Bytes(string sql) => System.Text.Encoding.Latin1.GetString(System.Text.Encoding.UTF8.GetBytes(sql));

    /// <summary>One letter can be several characters, and the same letter can be written in two ways. Nothing may tidy that up.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("4.0")]
    public async Task Combined_letters_and_text_from_right_to_left_arrive_as_they_were(string engine)
    {
        string[] texts = ["e\u0301 \u00E9", "\u0644\u0627 \uFEFB \u200Fשָׁלוֹם\u200E abc", "کتاب‌ها", "नमस्ते क्‍ष", "ก็ ที่", "각 \u1100\u1161\u11A8", "👩‍👩‍👧 🇪🇸", "\uFEFFx\u00A0\u2028", "Å Å Å"];
        var source = _folder.File("letters.fdb");
        await _folder.Sql(engine, source, $"""
            create table "שלום" (id integer not null primary key, "e{'\u0301'}" varchar(60) character set utf8 collate unicode, "é" blob sub_type text character set utf8, c char(40) character set utf8);
            create unique index "ایندکس" on "שלום" ("e{'\u0301'}");
            comment on table "שלום" is 'مرحبا e{'\u0301'}';
            commit;
            {string.Join('\n', texts.Select((text, i) => $"insert into \"שלום\" values ({i}, '{text}', '{text}', '{text}');"))}
            """, create: "default character set utf8");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Empty(result.Repairs);
        // A computer without this order of ICU sorts in its own way, but each text must be found by itself, through the index.
        foreach (var column in new[] { "\"e\u0301\"", "\"é\"", "c" })
            Assert.Equal(Enumerable.Repeat("1", texts.Length), await _folder.Values("5.0", result.Output!.Path, texts.Select((text, i) => Bytes(
                $"select count(*) from \"שלום\" where id = {i} and cast(trim({column}) as varchar(240) character set octets) = x'{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(text))}'"))));
        Assert.Equal("1", await _folder.Value("5.0", result.Output!.Path, Bytes($"select count(*) from \"שלום\" where \"e\u0301\" = _utf8 x'{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(texts[2]))}'")));
    }
}
