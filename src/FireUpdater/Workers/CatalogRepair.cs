using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Workers;

/// <summary>Access to the system tables of a working copy, for repairs. Only the 2.5 engine lets them be written.</summary>
internal abstract class CatalogRepair(WorkerRequest request)
{
    private const int UnicodeFss = 3, TextBlob = 1, CodeBlob = 2, LongestName = 31;

    protected WorkerRequest Request => request;

    protected Dictionary<string, List<Column>> Tables { get; } = new(StringComparer.Ordinal);

    protected sealed record Column(string Name, bool IsBlob, int SubType, bool IsName);

    /// <param name="Texts">The stored text of text columns, to find rows that belong together.</param>
    /// <param name="Changed">The columns that were wrong.</param>
    protected sealed record Row(string Key, Dictionary<string, object> Values, Dictionary<string, string> Texts, List<string> Changed)
    {
        public string Text(string column) => Texts.GetValueOrDefault(column, "");
    }

    /// <summary>A constraint and the rows it consists of, corrected.</summary>
    protected sealed record Constraint(Row Main, List<(string Table, Row Row)> Parts);

    /// <summary>What to store in place of text that is not valid UTF-8.</summary>
    protected virtual byte[] Correct(ReadOnlySpan<byte> bytes) => bytes.ToArray();

    /// <summary>
    /// The engine makes the names of security classes from a table's name. One that no longer fits is left empty: the
    /// engine makes a new class when the permissions of the table are put back.
    /// </summary>
    private string CorrectName(string column, ReadOnlySpan<byte> bytes)
    {
        var corrected = Correct(bytes);
        return corrected.Length > LongestName && column == "RDB$SECURITY_CLASS" ? "null" : Literal(corrected);
    }

    private static string Literal(ReadOnlySpan<byte> text) => $"_unicode_fss x'{Convert.ToHexString(text)}'";

    protected virtual byte[] CorrectCode(byte[] code) => code;

    protected Database Open() => new(request.Database, request.User, request.Password, writable: true);

    protected void ReadTables(Database database)
    {
        using var rows = database.Query("""
            select rf.rdb$relation_name, rf.rdb$field_name, f.rdb$field_type, coalesce(f.rdb$field_sub_type, 0), coalesce(f.rdb$character_set_id, 0)
            from rdb$relation_fields rf join rdb$fields f on f.rdb$field_name = rf.rdb$field_source join rdb$relations r on r.rdb$relation_name = rf.rdb$relation_name
            where rf.rdb$relation_name starting with 'RDB$' and r.rdb$view_blr is null and f.rdb$computed_blr is null
            """);
        while (rows.Read())
        {
            var table = rows.Text(0)!;
            if (!Tables.TryGetValue(table, out var columns)) Tables[table] = columns = [];
            columns.Add(new Column(rows.Text(1)!, rows.Number(2) == 261, (int)rows.Number(3), rows.Number(2) != 261 && rows.Number(4) == UnicodeFss));
        }
    }

    /// <summary>Reads rows with their values corrected: SQL text, or the content of a blob.</summary>
    protected List<Row> ReadRows(Database database, string table)
    {
        var columns = Tables[table];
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
                    row.Values[name] = valid ? Literal(text) : CorrectName(name, text);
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

    protected static void Delete(Database database, string table, Row row) => database.Execute($"delete from {table} where rdb$db_key = x'{row.Key}'");

    protected static void Insert(Database database, string table, Row row)
    {
        // The engine numbers and measures an index itself.
        var values = row.Values.Where(value => value.Key is not ("RDB$INDEX_ID" or "RDB$STATISTICS")).ToList();
        database.Execute($"insert into {table} ({string.Join(", ", values.Select(value => value.Key))}) values ({string.Join(", ", values.Select(value => value.Value as string ?? "?"))})",
            values.Select(value => value.Value).OfType<byte[]>().Select(blob => database.CreateBlob(blob)).ToArray());
    }

    protected List<Constraint> TakeOffConstraints(Database database, Func<Constraint, bool> isInTheWay)
    {
        var constraints = FindConstraints(database, isInTheWay);
        foreach (var constraint in constraints.OrderByDescending(Order)) Delete(database, "RDB$RELATION_CONSTRAINTS", constraint.Main);
        return constraints;
    }

    /// <param name="inactive">Leaves their indexes for the new Firebird to build.</param>
    protected void PutBack(List<Constraint> constraints, bool inactive = false)
    {
        if (inactive)
            foreach (var (_, row) in constraints.SelectMany(constraint => constraint.Parts).Where(part => part.Table == "RDB$INDICES")) row.Values["RDB$INDEX_INACTIVE"] = "1";
        foreach (var kind in constraints.GroupBy(Order).OrderBy(kind => kind.Key))
        {
            using var database = Open();
            foreach (var constraint in kind)
                foreach (var (table, row) in constraint.Parts) Insert(database, table, row);
            database.Commit();
        }
    }

    /// <summary>A primary key needs columns that are NOT NULL, and a foreign key the key it refers to.</summary>
    private static int Order(Constraint constraint) => constraint.Main.Text("RDB$CONSTRAINT_TYPE") switch { "NOT NULL" => 1, "FOREIGN KEY" => 3, _ => 2 };

    /// <summary>
    /// The constraints that are in the way of a repair, and the foreign keys that refer to them. The engine refuses to
    /// change what belongs to a constraint, so it is taken off and put back, as a restore would.
    /// </summary>
    private List<Constraint> FindConstraints(Database database, Func<Constraint, bool> isInTheWay)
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
        var inTheWay = all.Where(isInTheWay).ToHashSet();
        var keys = inTheWay.Select(constraint => constraint.Main.Text("RDB$CONSTRAINT_NAME")).ToHashSet(StringComparer.Ordinal);
        // A key cannot be taken off while another table refers to it.
        inTheWay.UnionWith(all.Where(constraint => references[constraint.Main.Text("RDB$CONSTRAINT_NAME")].Any(row => keys.Contains(row.Text("RDB$CONST_NAME_UQ")))));
        return all.Where(inTheWay.Contains).ToList();
    }
}
