namespace FireUpdater.Tests;

/// <summary>Often a backup is all that is left of an old database.</summary>
public sealed class BackupTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private async Task<string> Backup(string engine, string database, string name)
    {
        var result = await Tool.Run(new Engine(engine), "gbak", ["-b", database, name], _folder.Path, null, null, null, TestFolder.Cancel);
        Assert.True(result.ExitCode == 0, string.Join("\n", result.Output));
        return _folder.File(name);
    }

    [Theory]
    [InlineData("2.5", "3.0"), InlineData("2.5", "5.0"), InlineData("3.0", "5.0"), InlineData("4.0", "5.0")]
    public async Task A_backup_upgrades_like_its_database(string engine, string target)
    {
        var database = engine == "2.5" ? _folder.Fixture("fb21-employee") : _folder.File("d.fdb");
        if (engine != "2.5") await _folder.Sql(engine, database, engine == "3.0" ? SampleDatabases.From30 : SampleDatabases.From40, create: "");
        // By its content, not its name.
        var backup = await Backup(engine, database, "saved Ω.old".Replace("Ω", engine == "3.0" ? "x" : "ñ"));
        var before = TestFolder.Hash(backup);

        var result = await _folder.Upgrade(_folder.Options(backup, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(engine, result.SourceVersion);
        Assert.Contains(result.Problems, problem => problem.Title.Contains("This is a backup"));
        Assert.Equal(before, TestFolder.Hash(backup));
        Assert.Equal(new[] { Path.GetFileName(backup), Path.GetFileName(database), Path.GetFileName(result.Output!.Path) }.Order(), _folder.Contents, StringComparer.OrdinalIgnoreCase);
        // The database itself and its backup hold the same.
        var differences = await Verifier.Run(Location.Parse(database), Location.Parse(backup), _folder.Options(database), _folder, TestFolder.Cancel);
        Assert.DoesNotContain(differences, difference => difference.Severity == Severity.Error);
    }

    /// <summary>The database is read-only as well, which has to survive.</summary>
    [Fact]
    public async Task A_backup_with_a_name_gbak_cannot_take_works_too()
    {
        var database = _folder.Fixture("fb20-clean");
        HeaderPage.MakeCopyReadOnly(database, 11);
        var backup = await Backup("2.5", database, "a.fbk");
        File.Move(backup, _folder.File("Ω漢.fbk"));

        var result = await _folder.Upgrade(_folder.Options(_folder.File("Ω漢.fbk")));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.True(HeaderPage.Read(_folder.File("Ω漢.fb50.fdb")).ReadOnly);
    }

    /// <summary>Made by the gbak of 2.0. That of 2.5 refuses such names, also when it restores.</summary>
    [Fact]
    public async Task A_backup_with_names_in_an_unknown_character_set_asks_for_it()
    {
        var backup = await Backup("2.0", _folder.Fixture("fb20-accents"), "d.fbk");
        File.Delete(_folder.File("fb20-accents.fdb"));

        var stopped = await _folder.Upgrade(_folder.Options(backup));
        Assert.Null(stopped.Output);
        var question = stopped.Problems.Single(problem => problem.Question is { AboutNames: true }).Question!;

        var result = await _folder.Upgrade(_folder.Options(backup) with { NameCharset = "WIN1252", DataCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.NotEmpty(question.Samples);
        Assert.Contains("País", Assert.Single(result.Problems, problem => problem.Title.StartsWith("Programs that use these names", StringComparison.Ordinal)).Items);
        await _folder.Sql("5.0", result.Output!.Path, "select count(\"Año\") from \"País\";");
    }

    /// <summary>No engine shipped here reads a file of Firebird 1.x, but 1.5 can back it up, and 2.0 restores that.</summary>
    [Theory]
    [InlineData("3.0", false), InlineData("4.0", false), InlineData("5.0", false), InlineData("5.0", true)]
    public async Task A_Firebird_1_5_database_is_upgraded(string target, bool fromBackup)
    {
        var source = _folder.Fixture("fb15-old");
        if (fromBackup)
        {
            var made = await Tool.Run(Engine.V15, "gbak", ["-b", "-user", "SYSDBA", "-password", "none", source, _folder.File("a.gbk")], _folder.Path, null, null, null, TestFolder.Cancel);
            Assert.True(made.ExitCode == 0, string.Join("\n", made.Output));
            source = _folder.File("a.gbk");
        }
        var before = TestFolder.Hash(source);

        var result = await _folder.Upgrade(_folder.Options(source, target) with { NameCharset = "WIN1252" });

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(before, TestFolder.Hash(source));
        Assert.Contains(result.Problems, problem => problem.Title == (fromBackup ? "This is a backup, not a database" : "This is a Firebird 1.5 database"));
        // Read by hand from the original with the isql of 1.5.
        var rows = await _folder.Values(target, result.Output!.Path, [
            .. new[] { "name", "balance", "big", "changed", "cast(note as varchar(50))", "title", "ratio" }.Select(column => $"select {column} from customer order by id"),
            "select country from totals(0) order by 1", "select total from totals(0) order by country", "select gen_id(g_customer, 0) from rdb$database", "select gen_id(g_big, 0) from rdb$database", "select text from log"]);
        Assert.Equal(["José Núñez", "Zoë", "NULL", "1234.56", "0.00", "0.00", "9223372036854775807", "-9223372036854775807", "NULL",
            "1999-12-31 23:59:59.9999", "9999-12-31 00:00:00.0000", "NULL", "El corazón de la ñ", "", "NULL", "José Núñez #1", "Zoë #2", "NULL",
            "1E-300", "-1.5", "NULL", "España", "Åland", "1234.56", "0.00", "78", "5000000000", "cambió Zoë"], rows);
    }

    [Fact]
    public async Task A_damaged_Firebird_1_5_database_is_refused()
    {
        var source = _folder.Fixture("fb15-old");
        var bytes = await File.ReadAllBytesAsync(source, TestFolder.Cancel);
        // The page with the rows of LOG becomes empty, as after a disk error.
        var at = bytes.AsSpan().IndexOf("cambi"u8) / 2048 * 2048;
        bytes.AsSpan(at, 2048).Clear();
        await File.WriteAllBytesAsync(source, bytes, TestFolder.Cancel);

        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(_folder.Options(source)));

        Assert.Contains("Firebird 1.5 could not read this database", error.Message);
        Assert.Equal(["fb15-old.fdb"], _folder.Contents);
    }

    [Fact]
    public async Task A_name_that_says_the_wrong_thing_does_not_matter()
    {
        var database = _folder.Fixture("fb20-clean");
        var backup = await Backup("2.5", database, "really-a-backup.fdb");
        File.Move(database, _folder.File("really-a-database.fbk"));

        foreach (var source in new[] { backup, _folder.File("really-a-database.fbk") })
        {
            var result = await _folder.Upgrade(_folder.Options(source));
            Assert.True(result.Verified, UpgradeTests.Describe(result));
        }
    }

    [Fact]
    public async Task A_shadow_in_use_is_left_alone_and_is_no_source_itself()
    {
        var (source, shadow) = (_folder.File("source.fdb"), _folder.File("source.shd"));
        await _folder.Sql("2.5", source, $"create table t (id integer); commit; insert into t values (7); commit; create shadow 1 '{shadow}'; insert into t values (8);", create: "");
        var before = TestFolder.Hash(shadow);

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal("15", await _folder.Value("5.0", result.Output!.Path, "select sum(id) from t"));
        Assert.Contains("is a shadow", (await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(_folder.Options(shadow) with { Output = new Location(null, _folder.File("other.fdb")) }))).Message);
        Assert.Equal(before, TestFolder.Hash(shadow));
    }

    /// <summary>gbak would ask for the next disk here, and wait for ever.</summary>
    [Theory]
    [InlineData("2.0"), InlineData("2.5"), InlineData("4.0")]
    public async Task A_backup_that_ends_too_early_is_refused(string engine)
    {
        var database = engine == "4.0" ? _folder.File("d.fdb") : _folder.Fixture("fb20-clean");
        if (engine == "4.0") await _folder.Sql(engine, database, SampleDatabases.From40, create: "");
        var backup = await Backup(engine, database, "a.fbk");
        var bytes = await File.ReadAllBytesAsync(backup, TestFolder.Cancel);
        File.Delete(database);
        foreach (var length in new[] { bytes.Length / 4, bytes.Length / 2, bytes.Length - 600 })
        {
            await File.WriteAllBytesAsync(backup, bytes[..length], TestFolder.Cancel);

            var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(_folder.Options(backup)));

            Assert.Contains("could not restore this backup", error.Message);
            Assert.Equal(["a.fbk"], _folder.Contents);
        }
    }
}
