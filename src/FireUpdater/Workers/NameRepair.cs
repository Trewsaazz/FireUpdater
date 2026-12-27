using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Workers;

/// <summary>
/// Corrects names, comments and code that are not valid UTF-8, in the system tables of a working copy.
/// </summary>
/// <remarks>
/// gbak has an option for this, but it converts text that was right as well, forgets the comment on the database, and
/// leaves the old names in compiled code, so that a restore fails when code uses an accented name.
/// </remarks>
internal sealed class NameRepair(WorkerRequest request) : CatalogRepair(request)
{
    /// <summary>Not needed when all that is wrong are letters in two halves.</summary>
    private readonly Encoding? _encoding = request.NameCharset is { } name ? TextRepair.ForCharset(name) : null;
    private List<(byte[] Wrong, byte[] Right)> _names = [];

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
            constraints = TakeOffConstraints(database, constraint => constraint.Parts.Any(part => part.Row.Changed.Count > 0));
            database.Commit();
        }
        var changed = constraints.Count;
        foreach (var turn in Tables.Keys.GroupBy(Turn).OrderBy(turn => turn.Key))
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
        PutBack(constraints);
        return changed;
    }

    private List<(byte[], byte[])> ReadWrongNames(Database database)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (table, columns) in Tables)
        {
            var texts = columns.Where(column => column.IsName).ToList();
            if (texts.Count == 0) continue;
            using var rows = database.Query($"select {string.Join(", ", texts.Select(column => column.Name))} from {table}");
            while (rows.Read())
                for (var i = 0; i < texts.Count; i++)
                    if (!rows.IsNull(i) && !TextRepair.IsValidUtf8(rows.Bytes(i))) names.Add(rows.RawName(i));
        }
        return names.Select(name => Encoding.Latin1.GetBytes(name)).Select(name => (name, Correct(name))).ToList();
    }

    protected override byte[] Correct(ReadOnlySpan<byte> bytes) => TextRepair.JoinHalves(bytes) ?? Encoding.UTF8.GetBytes(_encoding!.GetString(bytes));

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
    protected override byte[] CorrectCode(byte[] code)
    {
        foreach (var (wrong, right) in _names)
        {
            byte[] find = [(byte)wrong.Length, .. wrong], replacement = [(byte)right.Length, .. right];
            for (var at = 0; code.AsSpan(at).IndexOf(find) is >= 0 and var next;)
            {
                at += next;
                if (IsInText(code, at)) { at++; continue; }
                code = [.. code.AsSpan(0, at), .. replacement, .. code.AsSpan(at + find.Length)];
                at += replacement.Length;
            }
        }
        return code;
    }

    /// <summary>
    /// A tab or a line break in a text looks like the length of a name of 9, 10 or 13 letters. A text starts with
    /// blr_literal (21), then blr_text (14) or blr_text2 (15) and a character set, then two bytes of length.
    /// </summary>
    private static bool IsInText(byte[] code, int at)
    {
        static bool IsText(byte value) => value is >= 32 or 9 or 10 or 13;
        for (var start = at; start >= 4 && IsText(code[start]); start--)
        {
            var length = code[start - 2] | code[start - 1] << 8;
            var isStart = code[start - 4] == 21 && code[start - 3] == 14 || start >= 6 && code[start - 6] == 21 && code[start - 5] == 15;
            if (isStart && start + length > at && start + length <= code.Length && code.AsSpan(start, length).ToArray().All(IsText)) return true;
        }
        return false;
    }
}
