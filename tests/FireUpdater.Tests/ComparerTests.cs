namespace FireUpdater.Tests;

/// <summary>"Identical" is only worth something when every difference is noticed, also where nobody thought of looking.</summary>
public sealed class ComparerTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private Task<Fingerprint> Read(string engine, string database) =>
        WorkerProcess.Run<Fingerprint>(new WorkerRequest(WorkerTask.Fingerprint, engine, database), _folder.Path, null, TestFolder.Cancel);

    private async Task<List<Difference>> Verify(string first, string second) =>
        await Verifier.Run(Location.Parse(first), Location.Parse(second), _folder.Options(first), _folder, TestFolder.Cancel);

    /// <summary>
    /// Changes everything the program knows about a database, one thing at a time. A system table column that a later
    /// Firebird adds is included by itself.
    /// </summary>
    [Theory]
    [InlineData("fb21-clean"), InlineData("fb21-employee"), InlineData("4.0")]
    public async Task Every_single_property_counts(string database)
    {
        var source = database == "4.0" ? _folder.File("source.fdb") : _folder.Fixture(database);
        if (database == "4.0") await _folder.Sql("4.0", source, SampleDatabases.From40, create: "");
        var result = await _folder.Upgrade(_folder.Options(source));
        Assert.True(result.Verified, UpgradeTests.Describe(result));
        var before = await Read(database == "4.0" ? "4.0" : "2.5", source);
        var after = await Read("5.0", result.Output!.Path);
        var usual = Comparer.Compare(before, after, []).Count;
        Assert.DoesNotContain(Comparer.Compare(before, after, []), difference => difference.Severity == Severity.Error);

        var missed = new List<string>();
        var (tried, previous) = (0, "");
        // Compiled code with a source next to it is a warning, because an owner may have compiled it again since.
        void Expect(string what, bool mayBeWarning = false)
        {
            tried++;
            var found = Comparer.Compare(before, after, []);
            if (!(mayBeWarning ? found.Count > usual : found.Any(difference => difference.Severity == Severity.Error))) missed.Add(what);
        }

        // Only the rows of one system table at a time, with the two that others refer to: the whole takes minutes.
        var (allBefore, allAfter) = (before.Objects, after.Objects);
        SortedDictionary<string, SortedDictionary<string, string>> Part(SortedDictionary<string, SortedDictionary<string, string>> all, string table) =>
            new(all.Where(row => row.Key[..row.Key.IndexOf(' ')] is var name && (name == table || name is "RDB$INDICES" or "RDB$RELATIONS")).ToDictionary(), StringComparer.Ordinal);
        foreach (var (key, original) in allBefore.ToList())
        {
            var table = key[..key.IndexOf(' ')];
            if (previous != table)
            {
                (before.Objects, after.Objects, previous) = (Part(allBefore, table), Part(allAfter, table), table);
                usual = Comparer.Compare(before, after, []).Count;
            }
            var row = after.Objects[key];
            after.Objects.Remove(key);
            Expect($"{key} removed");
            after.Objects[key] = row;
            before.Objects.Remove(key);
            // From 3.0 on, using a domain or an exception needs a permission, which a restore gives to everyone.
            if (table != "RDB$USER_PRIVILEGES") Expect($"{key} added");
            before.Objects[key] = original;
            foreach (var column in before.ObjectColumns.Intersect(after.ObjectColumns).Where(column => column.StartsWith(table + ".", StringComparison.Ordinal)).Select(column => column[(table.Length + 1)..]))
            {
                var had = row.TryGetValue(column, out var value);
                row[column] = (value ?? "") + "7";
                Expect($"{key} {column}", before.CodeColumns.Contains(column));
                if (had) row[column] = value!;
                else row.Remove(column);
            }
        }
        (before.Objects, after.Objects) = (allBefore, allAfter);
        usual = Comparer.Compare(before, after, []).Count;
        foreach (var list in new[] { after.Generators, after.Identities })
            foreach (var (name, value) in list.ToList())
            {
                list[name] = value + "1";
                Expect($"{name} counted on");
                list.Remove(name);
                Expect($"{name} gone");
                list[name] = value;
            }
        foreach (var table in after.Tables)
        {
            var (rows, hash) = (table.Rows, table.Hash);
            table.Rows++;
            Expect($"{table.Name} rows");
            (table.Rows, table.Hash) = (rows, hash[..^1] + (hash[^1] == '0' ? '1' : '0'));
            Expect($"{table.Name} values");
            table.Hash = hash;
        }

        Assert.True(missed.Count == 0, $"{missed.Count} of {tried} changes were not noticed:\n{string.Join("\n", missed.Take(40))}");
        Assert.True(tried > 300, $"Only {tried} changes were tried.");
    }

    [Fact]
    public async Task The_counter_of_an_identity_column_counts()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("3.0", source, """
            create table t (id integer generated by default as identity primary key, x integer);
            create table later (id bigint generated by default as identity (start with 10) primary key);
            create table never (id integer generated by default as identity primary key);
            insert into t (x) values (1); insert into t (x) values (2); insert into later default values;
            """, create: "");
        var result = await _folder.Upgrade(_folder.Options(source));
        Assert.True(result.Verified, UpgradeTests.Describe(result));

        await _folder.Sql("5.0", result.Output!.Path, "alter table t alter column id restart with 1;");

        var difference = Assert.Single(await Verify(source, result.Output.Path), difference => difference.Severity == Severity.Error);
        Assert.Contains("T.ID", difference.What);
    }

    [Fact]
    public async Task Code_without_its_source_is_compared_in_its_compiled_form()
    {
        foreach (var number in new[] { "1", "2" })
            await _folder.Sql("2.5", _folder.File($"p{number}.fdb"), $"set term ^; create procedure p returns (x integer) as begin x = {number}; suspend; end^ set term ;^ commit; update rdb$procedures set rdb$procedure_source = null;", create: "");

        var difference = Assert.Single(await Verify(_folder.File("p1.fdb"), _folder.File("p2.fdb")), difference => difference.Severity == Severity.Error);
        Assert.Contains("Procedure P", difference.What);
        Assert.Contains("compiled code", difference.Detail);

        // Nobody can say whether hidden code still compiles, so the check says so.
        var check = await _folder.Check(_folder.Options(_folder.File("p1.fdb")));
        Assert.Contains(check.Problems, problem => problem.Items.Contains("procedure P") && problem.Title.Contains("source"));
    }

    [Fact]
    public async Task A_table_of_a_user_may_have_a_name_like_the_engines_own()
    {
        await _folder.Sql("2.5", _folder.File("p1.fdb"), "create table rdb$mine (id integer, x integer); create index ix_mine on rdb$mine (x); grant select on rdb$mine to joe;", create: "");
        await _folder.Sql("2.5", _folder.File("p2.fdb"), "create table rdb$mine (id integer, x integer default 7);", create: "");

        var differences = (await Verify(_folder.File("p1.fdb"), _folder.File("p2.fdb"))).Where(difference => difference.Severity == Severity.Error).ToList();

        Assert.Contains(differences, difference => difference.What == "Index IX_MINE");
        Assert.Contains(differences, difference => difference.What == "Column RDB$MINE.X");
        Assert.Contains(differences, difference => difference.What.StartsWith("Permission JOE"));
    }

    [Fact]
    public void Another_dialect_or_a_table_that_cannot_be_read_is_an_error()
    {
        static List<string> Errors(Fingerprint before, Fingerprint after) => Comparer.Compare(before, after, []).Where(difference => difference.Severity == Severity.Error).Select(difference => difference.What).ToList();

        Assert.Empty(Errors(new Fingerprint { Dialect = 3 }, new Fingerprint { Dialect = 3 }));
        Assert.Equal(["SQL dialect"], Errors(new Fingerprint { Dialect = 1 }, new Fingerprint { Dialect = 3 }));
        // Neither may pass because the other side cannot be read either.
        var damaged = new Fingerprint { Dialect = 3 };
        damaged.UnreadableTables["T"] = "damaged";
        Assert.Equal(["Table T"], Errors(damaged, new Fingerprint { Dialect = 3 }));
        Assert.Equal(["Table T"], Errors(new Fingerprint { Dialect = 3 }, damaged));
    }

    [Fact]
    public void What_is_around_the_data_is_compared_too()
    {
        static Fingerprint Any(Action<Fingerprint>? change = null)
        {
            var any = new Fingerprint { Dialect = 3, Owner = "JOE", ForcedWrites = true, SweepInterval = 20000, Shadows = 1, PageSize = 8192 };
            any.Tables.Add(new TableFingerprint { Name = "T", Rows = 1, Hash = "1" });
            any.Computed.Add(new TableFingerprint { Name = "T", Rows = 1, Hash = "1" });
            any.ObjectColumns.Add("RDB$COLLATIONS.RDB$SPECIFIC_ATTRIBUTES");
            any.Objects["RDB$COLLATIONS C"] = new() { ["RDB$SPECIFIC_ATTRIBUTES"] = "COLL-VERSION=49.192.5.41;NUMERIC-SORT=1" };
            change?.Invoke(any);
            return any;
        }
        static void Expect(Severity severity, string what, Action<Fingerprint> change) =>
            Assert.Equal([(severity, what)], Comparer.Compare(Any(), Any(change), []).Select(difference => (difference.Severity, difference.What)));

        Assert.Empty(Comparer.Compare(Any(), Any(), []));
        Expect(Severity.Error, "Table U", after => after.Tables.Add(new TableFingerprint { Name = "U" }));
        Expect(Severity.Warning, "Computed columns of T", after => after.Computed[0].Error = "no such function");
        Expect(Severity.Warning, "Owner", after => after.Owner = "ANN");
        Expect(Severity.Warning, "Forced writes", after => after.ForcedWrites = false);
        Expect(Severity.Warning, "Sweep interval", after => after.SweepInterval = 0);
        Expect(Severity.Warning, "Shadow", after => after.Shadows = 0);
        Expect(Severity.Note, "Page size", after => after.PageSize = 16384);
        // Another version of Unicode comes with another Firebird. Another order of sorting does not.
        Expect(Severity.Note, "Collation C", after => after.Objects["RDB$COLLATIONS C"]["RDB$SPECIFIC_ATTRIBUTES"] = "COLL-VERSION=153.88;NUMERIC-SORT=1");
        Expect(Severity.Error, "Collation C", after => after.Objects["RDB$COLLATIONS C"]["RDB$SPECIFIC_ATTRIBUTES"] = "COLL-VERSION=153.88");
    }

    /// <summary>What an upgrade changes itself is let through, and what only looks like it is not.</summary>
    [Fact]
    public void Only_the_expected_differences_pass()
    {
        const char s = ObjectReader.Separator;
        static Dictionary<string, string> Row(params string[] pairs) => pairs.Select(pair => pair.Split('=')).ToDictionary(pair => pair[0], pair => pair[1]);
        static Fingerprint With(string version, params (string Key, Dictionary<string, string> Row)[] objects)
        {
            var all = new Fingerprint { Dialect = 3, Owner = "JOE", EngineVersion = version };
            foreach (var (key, row) in objects)
            {
                all.Objects[key] = new(row, StringComparer.Ordinal);
                all.ObjectColumns.UnionWith(row.Keys.Select(column => $"{key[..key.IndexOf(' ')]}.{column}"));
            }
            return all;
        }
        static bool Passes(Fingerprint before, Fingerprint after, params string[] replaced) => Comparer.Compare(before, after, replaced).All(difference => difference.Severity != Severity.Error);
        const string old = "WI-V2.5.9", recent = "WI-V3.0.14";

        // A new permission: only those that a restore gives, and only to whom it gives them.
        static (string, Dictionary<string, string>) Permission(string user, string privilege, string type) =>
            ($"RDB$USER_PRIVILEGES {user}{s}8{s}{privilege}{s}G{s}{type}{s}", Row($"RDB$USER={user}", $"RDB$PRIVILEGE={privilege}", $"RDB$OBJECT_TYPE={type}", "RDB$RELATION_NAME=G"));
        foreach (var (version, user, privilege, type, passes) in new[]
        {
            (old, "PUBLIC", "G", "14", true), (old, "JOE", "G", "14", true), (old, "ANN", "G", "14", false), (old, "PUBLIC", "X", "15", true), (old, "ANN", "X", "15", false),
            (old, "PUBLIC", "X", "5", false), (old, "PUBLIC", "S", "0", false), (recent, "PUBLIC", "G", "17", true), (recent, "PUBLIC", "G", "14", false), (recent, "PUBLIC", "X", "15", false),
        })
            Assert.True(passes == Passes(With(version), With("", Permission(user, privilege, type))), $"{version} {user} {privilege} {type}");

        // A replaced function: its own rows, and nothing beside them.
        var library = With(old, ("RDB$FUNCTIONS LPAD", Row("RDB$MODULE_NAME=ib_udf")), ("RDB$FUNCTION_ARGUMENTS LPAD" + s + "0", Row("RDB$FIELD_SOURCE=")));
        (string, Dictionary<string, string>)[] built = [("RDB$FUNCTIONS LPAD", Row("RDB$MODULE_NAME=")), ("RDB$FUNCTION_ARGUMENTS LPAD" + s + "0", Row("RDB$FIELD_SOURCE=RDB$7")), ("RDB$FUNCTION_ARGUMENTS LPAD" + s + "1", Row("RDB$FIELD_SOURCE=RDB$8")), ("RDB$FIELDS RDB$7", Row("RDB$FIELD_TYPE=37")), ("RDB$FIELDS RDB$8", Row("RDB$FIELD_TYPE=8"))];
        Assert.True(Passes(library, With("", built), "LPAD"));
        Assert.False(Passes(library, With("", built)));
        Assert.False(Passes(library, With("", built), "RPAD"));
        Assert.False(Passes(library, With("", [.. built, ("RDB$FUNCTIONS OTHER", Row("RDB$MODULE_NAME="))]), "LPAD"));
        Assert.False(Passes(library, With("", [.. built, ("RDB$FIELDS RDB$9", Row("RDB$FIELD_TYPE=8"))]), "LPAD"));

        // Columns that are declared in another way: only where the text asks for it, and only so far.
        static Fingerprint Column(string charset, string letters, string bytes, Action<TableFingerprint>? text = null)
        {
            var all = With(old, ("RDB$RELATION_FIELDS T" + s + "C", Row("RDB$FIELD_SOURCE=RDB$1")), ("RDB$FIELDS RDB$1", Row($"RDB$CHARACTER_SET_ID={charset}", $"RDB$CHARACTER_LENGTH={letters}", $"RDB$FIELD_LENGTH={bytes}")));
            all.Tables.Add(new TableFingerprint { Name = "T", Rows = 1, Hash = "1" });
            text?.Invoke(all.Tables[0]);
            return all;
        }
        Assert.True(Passes(Column("2", "9", "9", text => text.AccentedAscii["C"] = 1), Column("0", "9", "9")));
        Assert.False(Passes(Column("2", "9", "9"), Column("0", "9", "9")));
        Assert.False(Passes(Column("2", "9", "9", text => text.AccentedAscii["C"] = 1), Column("4", "9", "9")));
        Assert.False(Passes(Column("53", "9", "9", text => text.AccentedAscii["C"] = 1), Column("0", "9", "9")));
        Assert.True(Passes(Column("3", "9", "27", text => text.Longest["C"] = 12), Column("3", "12", "36")));
        Assert.True(Passes(Column("4", "9", "36", text => text.Longest["C"] = 12), Column("4", "12", "48")));
        Assert.False(Passes(Column("3", "9", "27"), Column("3", "12", "36")));
        Assert.False(Passes(Column("3", "9", "27", text => text.Longest["C"] = 12), Column("3", "13", "39")));
        Assert.False(Passes(Column("3", "9", "27", text => text.Longest["C"] = 12), Column("3", "12", "48")));
        Assert.False(Passes(Column("3", "9", "27", text => text.Longest["D"] = 12), Column("3", "12", "36")));
    }

    /// <summary>Of 17 types, with several dimensions, bounds below zero, nulls, and text that is wrong or too long. Made by arrays.py.</summary>
    [Theory]
    [InlineData("3.0"), InlineData("4.0"), InlineData("5.0")]
    public async Task Arrays_keep_every_byte(string target)
    {
        var result = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb25-arrays"), target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(68, result.Rows);
    }

    /// <summary>No SQL can write an array, so the file is changed.</summary>
    [Fact]
    public async Task One_letter_in_an_array_counts()
    {
        var result = await _folder.Upgrade(_folder.Options(_folder.Fixture("fb21-employee")));
        Assert.True(result.Verified, UpgradeTests.Describe(result));
        var bytes = await File.ReadAllBytesAsync(result.Output!.Path, TestFolder.Cancel);
        var at = bytes.AsSpan().IndexOf("Japanese"u8);
        Assert.True(at > 0);
        bytes[at] = (byte)'j';
        await File.WriteAllBytesAsync(_folder.File("changed.fdb"), bytes, TestFolder.Cancel);

        var errors = (await Verify(result.Output.Path, _folder.File("changed.fdb"))).Where(difference => difference.Severity == Severity.Error);

        Assert.Equal("Table JOB", Assert.Single(errors).What);
    }

    /// <summary>The same definitions and the same rows, but what is calculated from them is something else.</summary>
    [Fact]
    public async Task Computed_columns_and_views_are_compared_by_what_they_return()
    {
        foreach (var name in new[] { "one.fdb", "another.fdb" })
            await _folder.Sql("5.0", _folder.File(name), """
                create table t (id integer not null primary key, c computed by (char_length(rdb$get_context('SYSTEM', 'DB_NAME'))));
                create view v (id, c) as select id, char_length(rdb$get_context('SYSTEM', 'DB_NAME')) from t;
                create view same (id) as select id from t;
                commit;
                insert into t (id) values (1);
                """, create: "");

        var differences = await Verify(_folder.File("one.fdb"), _folder.File("another.fdb"));

        Assert.Equal(["Computed columns of T", "View V"], differences.Where(difference => difference.Severity == Severity.Warning).Select(difference => difference.What));
        Assert.DoesNotContain(differences, difference => difference.Severity == Severity.Error);
    }

    [Fact]
    public async Task What_a_restore_does_not_keep_is_said()
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql("2.5", source, $"create table t (id integer); grant select on rdb$relations to joe; commit; create shadow 1 '{_folder.File("source.shd")}';", create: "page_size 4096");
        var shadow = TestFolder.Hash(_folder.File("source.shd"));

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));

        Assert.Contains(result.Differences, difference => difference.What == "Page size" && difference.Detail.Contains("was 4 KB, is 8 KB"));
        Assert.Contains(result.Differences, difference => difference.What.Contains("system tables") && difference.Detail.Contains("JOE: SELECT on RDB$RELATIONS"));
        Assert.Equal(shadow, TestFolder.Hash(_folder.File("source.shd")));
    }

    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task Names_may_contain_any_character(string engine)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, """"
            create table "a|b.c" ("x y" integer not null primary key, "X Y" integer unique, "it's ""quoted""" integer, "select" integer);
            create table "A|B.C" (" lead" integer not null primary key, constraint "f|k" foreign key (" lead") references "a|b.c" ("X Y"));
            create index "i|x" on "a|b.c" ("select"); create generator "g|1"; create exception "e|1" 'x';
            create view "v|1" ("a|1") as select "x y" from "a|b.c";
            grant select on "a|b.c" to "u|1";
            insert into "a|b.c" values (1, 2, 3, 4); insert into "A|B.C" values (2);
            """", create: "");

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.DoesNotContain(result.Problems, problem => problem.Title.Contains("code") || problem.Title.Contains("reserved"));
        Assert.Contains(await VerifyAfter("""drop index "i|x";"""), difference => difference.Severity == Severity.Error && difference.What == "Index i|x");

        async Task<List<Difference>> VerifyAfter(string sql)
        {
            await _folder.Sql("5.0", result.Output!.Path, sql);
            return await Verify(source, result.Output.Path);
        }
    }
}
