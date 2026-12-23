namespace FireUpdater.Tests;

/// <summary>Old databases that a plain gbak upgrade fails on, or silently leaves half working.</summary>
public sealed class ProblemTests : IDisposable
{
    private readonly TestFolder _folder = new();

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
        var names = Assert.Single(result.Problems, problem => problem.Title.Contains("reserved word"));
        Assert.Equal(["column T.BOOLEAN", "column T.OFFSET", "column T.OVER"], names.Items.Order());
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
        Assert.All(code.Items, item => Assert.Contains("SUSPEND could not be used without RETURNS", item));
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

    [Fact]
    public async Task External_tables_are_reported()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table log external file 'C:\\log.txt' (line char(10)); create table t (id integer);", create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Contains(result.Problems, problem => problem.Items.Contains("LOG"));
    }

    [Fact]
    public async Task A_damaged_page_stops_the_upgrade_and_names_the_table()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, "create table damaged (id integer, name varchar(200)); insert into damaged values (1, 'FINDTHISROW');", create: "page_size 4096");
        var bytes = await File.ReadAllBytesAsync(source, TestFolder.Cancel);
        var page = bytes.AsSpan().LastIndexOf("FINDTHISROW"u8) / 4096 * 4096;
        bytes.AsSpan(page, 4096).Fill(0xEE);
        await File.WriteAllBytesAsync(source, bytes, TestFolder.Cancel);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => _folder.Upgrade(_folder.Options(source)));

        Assert.Contains("DAMAGED", error.Message);
        Assert.Equal(["source.fdb"], _folder.Contents.Select(name => name.ToLowerInvariant()));
    }

    internal static void Patch(string file, ReadOnlySpan<byte> find, string latin1)
    {
        var bytes = File.ReadAllBytes(file);
        var at = bytes.AsSpan().IndexOf(find);
        Assert.True(at > 0);
        System.Text.Encoding.Latin1.GetBytes(latin1).CopyTo(bytes, at);
        File.WriteAllBytes(file, bytes);
    }
}
