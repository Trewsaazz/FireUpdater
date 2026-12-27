namespace FireUpdater.Tests;

/// <summary>The promise of the program, for each target. One class per target, because classes run side by side.</summary>
public abstract class OldDatabaseTests(string target) : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose()
    {
        _folder.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("fb20-clean"), InlineData("fb21-clean"), InlineData("fb21-employee"), InlineData("fb20-dialect1"), InlineData("fb20-reserved")]
    public async Task Old_databases_reach_every_version_identical(string fixture)
    {
        var source = _folder.Fixture(fixture);
        var before = TestFolder.Hash(source);

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(before, TestFolder.Hash(source));
        Assert.Equal(target, HeaderPage.Read(result.Output!.Path).Version);
        Assert.Equal([$"{fixture}.fb{target.Replace(".", "")}.fdb", $"{fixture}.fdb"], _folder.Contents);
    }

    [Fact]
    public async Task Accents_in_every_kind_of_name_are_corrected_and_the_code_still_runs()
    {
        var source = _folder.Fixture("fb20-accents");
        var before = TestFolder.Hash(source);

        var asked = await _folder.Upgrade(_folder.Options(source, target));
        Assert.True(asked.Problems.Single(problem => problem.Question is not null).Question!.AboutNames);

        var result = await _folder.Upgrade(_folder.Options(source, target) with { NameCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(before, TestFolder.Hash(source));
        var output = result.Output!.Path;
        // The value of the sequence was 41, and "Mañana" adds the next one to the year 2005.
        Assert.Equal("2047", await _folder.Value(target, output, "select r from q"));
        Assert.Equal("already right: ñ", await _folder.Value(target, output, "select cast(rdb$description as varchar(100) character set utf8) from rdb$relation_fields where rdb$relation_name = 'PLAIN' and rdb$field_name = 'ID'"));
        Assert.Equal("ñ base", await _folder.Value(target, output, "select cast(rdb$description as varchar(100) character set utf8) from rdb$database"));
        var remark = Assert.Single(result.Problems, problem => problem.Title == "Programs that use these names must connect with a character set now");
        Assert.Superset(new HashSet<string> { "País", "Año", "Mañana", "Dueño", "Señal", "ñ" }, remark.Items.ToHashSet());
        Assert.DoesNotContain(remark.Items, item => item.Contains('$') || item.Contains(' ') || item == "PLAIN");
        Assert.Contains("connect with WIN1252", remark.Advice);
        // The helper connects without a character set, and so cannot use these names itself.
        await _folder.Sql(target, output, """create view of_default as select cast("Código" as varchar(10) character set win1252) d from "País" where "Año" = 1999;""");
        await _folder.Sql(target, output, """insert into "País" ("Año") values (1999); insert into "Compañía" (id, "País", "Año") select 9, "Código", "Año" from "País" where "Año" = 1999;""");
        var texts = await _folder.Values(target, output,
        [
            "select cast(cast(rdb$message as varchar(20) character set win1252) as varchar(20) character set utf8) from rdb$exceptions", // byte for byte: Firebird gives it no character set
            "select cast(rdb$default_source as varchar(100) character set utf8) from rdb$fields where rdb$default_source is not null",
            "select cast(rdb$view_source as varchar(500) character set utf8) from rdb$relations where rdb$relation_name = 'V2'",
            "select cast(d as varchar(10) character set utf8) from of_default", // the byte it always was, as in the rows beside it
            "select count(*) from v2", // which leaves that one out
        ]);
        Assert.Equal(["Está mal", "default 'ñ'", "ñ", "2"], [texts[0], texts[1], texts[3], texts[4]]);
        Assert.EndsWith("""where p."Código" <> 'ñ'""", texts[2]);
        // Stops with an error if the role lost its permissions on the way.
        await _folder.Sql(target, output, """grant "Dueño" to bob;""");
        await _folder.Sql(target, output, """set role "Dueño"; select count(*) from "País"; select count(*) from "Descripción_del_año_y_la_edi";""", user: "BOB");
        await _folder.Sql(target, output, """update "País" set "Año" = 2020 where "Año" = 2005;""");
        // The foreign key passes the change on: 2020, and the sequence has moved on to 43.
        Assert.Equal("2063", await _folder.Value(target, output, "select r from q"));
    }
}

public sealed class OldDatabasesTo30Tests() : OldDatabaseTests("3.0");

public sealed class OldDatabasesTo40Tests() : OldDatabaseTests("4.0");

public sealed class OldDatabasesTo50Tests() : OldDatabaseTests("5.0");
