using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Workers;

/// <summary>
/// Corrects names, comments and code that are not valid UTF-8, in the system tables of a working copy. Only the 2.5
/// engine, which reads 2.0 to 2.5, lets these tables be written.
/// </summary>
/// <remarks>
/// gbak has an option for this, but it converts text that was right as well, forgets the comment on the database, and
/// leaves the old names in compiled code, so that a restore fails when code uses an accented name.
/// </remarks>
internal sealed class NameRepair(WorkerRequest request)
{
    private const int UnicodeFss = 3, TextBlob = 1, CodeBlob = 2;
    private readonly Encoding _encoding = TextRepair.ForCharset(request.NameCharset!)!;
    private readonly Dictionary<string, List<Column>> _tables = new(StringComparer.Ordinal);
    private List<(byte[] Wrong, byte[] Right)> _names = [];

    private sealed record Column(string Name, bool IsBlob, int SubType, bool IsName);

    /// <param name="Texts">The stored text of text columns, to find rows that belong together.</param>
    /// <param name="Changed">The columns that were wrong.</param>
    private sealed record Row(string Key, Dictionary<string, object> Values, Dictionary<string, string> Texts, List<string> Changed)
    {
        public string Text(string column) => Texts.GetValueOrDefault(column, "");
    }

    /// <summary>A constraint and the rows it consists of, corrected.</summary>
    private sealed record Constraint(Row Main, List<(string Table, Row Row)> Parts);

    /// <summary>
    /// The tables are corrected in this order: code is compiled at commit, which needs the names of tables and columns
    /// to be right already, and a permission can only be added for something that exists.
    /// </summary>
    private static int Turn(string table) => table switch
    {
        "RDB$PROCEDURES" or "RDB$PROCEDURE_PARAMETERS" or "RDB$TRIGGERS" => 2,
        "RDB$USER_PRIVILEGES" => 3,
        _ => 1,
    };

    public int Run()
    {
        List<Constraint> constraints;
        List<Row> columns;
        using (var database = Open())
        {
            ReadTables(database);
            _names = ReadWrongNames(database);
            columns = ReadRows(database, "RDB$RELATION_FIELDS");
            constraints = FindConstraints(database);
            foreach (var constraint in constraints.OrderByDescending(Order)) Delete(database, "RDB$RELATION_CONSTRAINTS", constraint.Main);
            database.Commit();
        }
        var changed = constraints.Count;
        foreach (var turn in _tables.Keys.GroupBy(Turn).OrderBy(turn => turn.Key))
        {
            using var database = Open(); // a new connection has no old names in its memory
            foreach (var table in turn)
                changed += table switch
                {
                    "RDB$GENERATORS" => RepairGenerators(database),
                    "RDB$USER_PRIVILEGES" => RepairPermissions(database),
                    _ => Repair(database, table),
                };
            // Taking a NOT NULL constraint off also clears the column's own mark.
            if (turn.Key == 1 && constraints.Count > 0)
                foreach (var column in columns.Where(column => column.Values.GetValueOrDefault("RDB$NULL_FLAG") is "1"))
                    database.Execute($"update rdb$relation_fields set rdb$null_flag = 1 where rdb$db_key = x'{column.Key}' and rdb$null_flag is distinct from 1");
            database.Commit();
        }
        foreach (var kind in constraints.GroupBy(Order).OrderBy(kind => kind.Key))
        {
            using var database = Open();
            foreach (var constraint in kind)
                foreach (var (table, row) in constraint.Parts) Insert(database, table, row);
            database.Commit();
        }
        return changed;
    }

    /// <summary>A primary key needs columns that are NOT NULL, and a foreign key the key it refers to.</summary>
    private static int Order(Constraint constraint) => constraint.Main.Text("RDB$CONSTRAINT_TYPE") switch { "NOT NULL" => 1, "FOREIGN KEY" => 3, _ => 2 };

    private Database Open() => new(request.Database, request.User, request.Password, writable: true);

    private void ReadTables(Database database)
    {
        using var rows = database.Query("""
            select rf.rdb$relation_name, rf.rdb$field_name, f.rdb$field_type, coalesce(f.rdb$field_sub_type, 0), coalesce(f.rdb$character_set_id, 0)
            from rdb$relation_fields rf join rdb$fields f on f.rdb$field_name = rf.rdb$field_source join rdb$relations r on r.rdb$relation_name = rf.rdb$relation_name
            where rf.rdb$relation_name starting with 'RDB$' and r.rdb$view_blr is null and f.rdb$computed_blr is null
            """);
        while (rows.Read())
        {
            var table = rows.Text(0)!;
            if (!_tables.TryGetValue(table, out var columns)) _tables[table] = columns = [];
            columns.Add(new Column(rows.Text(1)!, rows.Number(2) == 261, (int)rows.Number(3), rows.Number(2) != 261 && rows.Number(4) == UnicodeFss));
        }
    }

    private List<(byte[], byte[])> ReadWrongNames(Database database)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (table, columns) in _tables)
        {
            var texts = columns.Where(column => column.IsName).ToList();
            if (texts.Count == 0) continue;
            using var rows = database.Query($"select {string.Join(", ", texts.Select(column => column.Name))} from {table}");
            while (rows.Read())
                for (var i = 0; i < texts.Count; i++)
                    if (!rows.IsNull(i) && !TextRepair.IsValidUtf8(rows.Bytes(i))) names.Add(rows.RawName(i));
        }
        // The longest first, so that a name inside a longer one does not get in its way.
        return names.OrderByDescending(name => name.Length).Select(name => Encoding.Latin1.GetBytes(name)).Select(name => (name, Correct(name))).ToList();
    }

    private byte[] Correct(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetBytes(_encoding.GetString(bytes));

    /// <summary>Reads rows with their values corrected: SQL text, or the content of a blob.</summary>
    private List<Row> ReadRows(Database database, string table)
    {
        var columns = _tables[table];
        var result = new List<Row>();
        using var rows = database.Query($"select rdb$db_key, {string.Join(", ", columns.Select(column => column.Name))} from {table}");
        while (rows.Read())
        {
            var row = new Row(Convert.ToHexString(rows.Bytes(0)), [], [], []);
            for (var i = 0; i < columns.Count; i++)
            {
                var (name, isBlob, subType, isName) = columns[i];
                if (rows.IsNull(i + 1)) continue;
                if (isBlob)
                {
                    var content = database.ReadBlob(rows.BlobId(i + 1));
                    var corrected = subType == CodeBlob ? CorrectCode(content) : subType != TextBlob || TextRepair.IsValidUtf8(content) ? content : Correct(content);
                    row.Values[name] = corrected;
                    if (!corrected.AsSpan().SequenceEqual(content)) row.Changed.Add(name);
                }
                else if (isName)
                {
                    var text = rows.Bytes(i + 1).TrimEnd((byte)' ');
                    var valid = TextRepair.IsValidUtf8(text);
                    row.Texts[name] = Encoding.Latin1.GetString(text);
                    row.Values[name] = $"_unicode_fss x'{Convert.ToHexString(valid ? text : Correct(text))}'";
                    if (!valid) row.Changed.Add(name);
                }
                else if (rows.Columns[i + 1].Type is SqlType.Short or SqlType.Long or SqlType.Int64 or SqlType.Double) row.Values[name] = rows.Text(i + 1)!;
                else
                {
                    row.Texts[name] = rows.RawName(i + 1);
                    row.Values[name] = $"x'{Convert.ToHexString(rows.Bytes(i + 1))}'";
                }
            }
            result.Add(row);
        }
        return result;
    }

    private static void Delete(Database database, string table, Row row) => database.Execute($"delete from {table} where rdb$db_key = x'{row.Key}'");

    private static void Insert(Database database, string table, Row row)
    {
        // The engine numbers and measures an index itself.
        var values = row.Values.Where(value => value.Key is not ("RDB$INDEX_ID" or "RDB$STATISTICS")).ToList();
        database.Execute($"insert into {table} ({string.Join(", ", values.Select(value => value.Key))}) values ({string.Join(", ", values.Select(value => value.Value as string ?? "?"))})",
            values.Select(value => value.Value).OfType<byte[]>().Select(blob => database.CreateBlob(blob)).ToArray());
    }

    private int Repair(Database database, string table)
    {
        var wrong = ReadRows(database, table).Where(row => row.Changed.Count > 0).ToList();
        foreach (var row in wrong)
        {
            var changes = row.Changed.Select(column => $"{column} = {row.Values[column] as string ?? "?"}");
            // The engine's own summary of a table has its columns' names. Without it the engine makes a new one.
            if (table == "RDB$RELATIONS") changes = changes.Append("rdb$runtime = null");
            database.Execute($"update {table} set {string.Join(", ", changes)} where rdb$db_key = x'{row.Key}'",
                row.Changed.Select(column => row.Values[column]).OfType<byte[]>().Select(blob => database.CreateBlob(blob)).ToArray());
        }
        return wrong.Count;
    }

    /// <summary>
    /// The constraints that have something wrong in one of their rows. The engine refuses to change those rows while the
    /// constraint exists, so it is taken off and put back, as a restore would.
    /// </summary>
    private List<Constraint> FindConstraints(Database database)
    {
        var checks = ReadRows(database, "RDB$CHECK_CONSTRAINTS").ToLookup(row => row.Text("RDB$CONSTRAINT_NAME"));
        var references = ReadRows(database, "RDB$REF_CONSTRAINTS").ToLookup(row => row.Text("RDB$CONSTRAINT_NAME"));
        var triggers = ReadRows(database, "RDB$TRIGGERS").ToLookup(row => row.Text("RDB$TRIGGER_NAME"));
        var indices = ReadRows(database, "RDB$INDICES").ToLookup(row => row.Text("RDB$INDEX_NAME"));
        var segments = ReadRows(database, "RDB$INDEX_SEGMENTS").ToLookup(row => row.Text("RDB$INDEX_NAME"));

        var all = new List<Constraint>();
        foreach (var main in ReadRows(database, "RDB$RELATION_CONSTRAINTS"))
        {
            var name = main.Text("RDB$CONSTRAINT_NAME");
            var parts = new List<(string, Row)>();
            if (main.Text("RDB$INDEX_NAME") is { Length: > 0 } index)
            {
                parts.AddRange(indices[index].Select(row => ("RDB$INDICES", row)));
                parts.AddRange(segments[index].Select(row => ("RDB$INDEX_SEGMENTS", row)));
            }
            parts.Add(("RDB$RELATION_CONSTRAINTS", main));
            parts.AddRange(references[name].Select(row => ("RDB$REF_CONSTRAINTS", row)));
            if (main.Text("RDB$CONSTRAINT_TYPE") != "NOT NULL") // there it is the column's name
                parts.AddRange(checks[name].SelectMany(check => triggers[check.Text("RDB$TRIGGER_NAME")]).Select(row => ("RDB$TRIGGERS", row)));
            parts.AddRange(checks[name].Select(row => ("RDB$CHECK_CONSTRAINTS", row)));
            all.Add(new Constraint(main, parts));
        }
        var wrong = all.Where(constraint => constraint.Parts.Any(part => part.Row.Changed.Count > 0)).ToHashSet();
        var keys = wrong.Select(constraint => constraint.Main.Text("RDB$CONSTRAINT_NAME")).ToHashSet(StringComparer.Ordinal);
        // A key cannot be taken off while another table refers to it.
        wrong.UnionWith(all.Where(constraint => references[constraint.Main.Text("RDB$CONSTRAINT_NAME")].Any(row => keys.Contains(row.Text("RDB$CONST_NAME_UQ")))));
        return all.Where(wrong.Contains).ToList();
    }

    /// <summary>The engine refuses to rename a generator, so a new one takes over the value and the comment.</summary>
    private int RepairGenerators(Database database)
    {
        foreach (var row in ReadRows(database, "RDB$GENERATORS").Where(row => row.Changed.Contains("RDB$GENERATOR_NAME")))
        {
            var name = row.Text("RDB$GENERATOR_NAME");
            var value = database.Scalar($"select gen_id({Sql.Quote(name)}, 0) from rdb$database");
            var corrected = Sql.Quote(Encoding.Latin1.GetString(Correct(Encoding.Latin1.GetBytes(name))));
            database.Execute($"create generator {corrected}");
            if (row.Values.GetValueOrDefault("RDB$DESCRIPTION") is byte[] comment)
                database.Execute($"update rdb$generators set rdb$description = ? where rdb$generator_name = {row.Values["RDB$GENERATOR_NAME"]}", database.CreateBlob(comment));
            Delete(database, "RDB$GENERATORS", row);
            database.Execute($"set generator {corrected} to {value}");
        }
        return Repair(database, "RDB$GENERATORS");
    }

    /// <summary>
    /// The engine lets a permission be added and removed, not changed. Removing one also removes what its holder granted
    /// to others, so everything that is gone afterwards is added again.
    /// </summary>
    private int RepairPermissions(Database database)
    {
        var before = ReadRows(database, "RDB$USER_PRIVILEGES");
        foreach (var row in before.Where(row => row.Changed.Count > 0)) Delete(database, "RDB$USER_PRIVILEGES", row);
        var left = ReadRows(database, "RDB$USER_PRIVILEGES").Select(row => row.Key).ToHashSet();
        var missing = before.Where(row => !left.Contains(row.Key)).ToList();
        foreach (var row in missing) Insert(database, "RDB$USER_PRIVILEGES", row);
        return missing.Count;
    }

    /// <summary>In compiled code a name follows its length. A text in it follows two bytes of length, of which the second is 0.</summary>
    private byte[] CorrectCode(byte[] code)
    {
        foreach (var (wrong, right) in _names)
        {
            byte[] find = [(byte)wrong.Length, .. wrong], replacement = [(byte)right.Length, .. right];
            for (var at = 0; code.AsSpan(at).IndexOf(find) is >= 0 and var found; at += found + replacement.Length)
                code = [.. code.AsSpan(0, at + found), .. replacement, .. code.AsSpan(at + found + find.Length)];
        }
        return code;
    }
}
