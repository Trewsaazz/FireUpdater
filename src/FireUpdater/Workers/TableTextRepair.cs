using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Workers;

/// <summary>
/// Corrects text in tables of a working copy that is not valid UTF-8 although its column says so. gbak can do this for
/// UNICODE_FSS only, not for UTF8, and spoils what was right in the same column.
/// </summary>
/// <remarks>
/// The engine works out index keys for the old text too and fails on it. So the indexes of these tables are switched
/// off in the copy, and the new Firebird builds them after the restore.
/// </remarks>
internal sealed class TableTextRepair(WorkerRequest request, Action<string, long> progress) : CatalogRepair(request)
{
    /// <summary>A longer literal would not fit in a statement.</summary>
    private const int LongestLiteral = 10_000;

    private readonly TextCharsets _charsets = TextCharsets.Parse(request.DataCharset)!;

    public long Run()
    {
        // The names are UTF-8 by now, and a NONE connection takes them as bytes.
        var tables = Request.Lines.Select(line => line.Split(WorkerRequest.Separator).Select(name => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name))).ToArray()).ToList();
        var names = tables.Select(table => table[0]).ToHashSet(StringComparer.Ordinal);
        List<Constraint> keys;
        List<Row> triggers;
        using (var database = Open())
        {
            ReadTables(database);
            // A repair is not a change by a user: nothing may be logged, stamped or refused.
            triggers = ReadRows(database, "RDB$TRIGGERS").Where(row => names.Contains(row.Text("RDB$RELATION_NAME")) && Number(row, "RDB$SYSTEM_FLAG") == 0 && Number(row, "RDB$TRIGGER_INACTIVE") == 0).ToList();
            foreach (var trigger in triggers) Switch(database, "RDB$TRIGGERS", "RDB$TRIGGER_INACTIVE", trigger, 1);
            keys = TakeOffConstraints(database, constraint => names.Contains(constraint.Main.Text("RDB$RELATION_NAME")) && constraint.Main.Text("RDB$INDEX_NAME") != "");
            foreach (var index in ReadRows(database, "RDB$INDICES").Where(row => names.Contains(row.Text("RDB$RELATION_NAME")))) Switch(database, "RDB$INDICES", "RDB$INDEX_INACTIVE", index, 1);
            database.Commit();
        }
        long changed = 0;
        using (var database = Open())
        {
            foreach (var table in tables) changed += Repair(database, table[0], table[1..], changed);
            foreach (var trigger in triggers) Switch(database, "RDB$TRIGGERS", "RDB$TRIGGER_INACTIVE", trigger, 0);
            database.Commit();
        }
        foreach (var (table, row) in keys.SelectMany(key => key.Parts))
            if (table == "RDB$INDICES") row.Values["RDB$INDEX_INACTIVE"] = "1";
        PutBack(keys);
        return changed;
    }

    private static string Readable(string raw) => TextRepair.Lenient(Encoding.Latin1.GetBytes(raw));

    private static int Number(Row row, string column) => row.Values.GetValueOrDefault(column) is string value ? int.Parse(value) : 0;

    private static void Switch(Database database, string table, string column, Row row, int value) =>
        database.Execute($"update {table} set {column} = {value} where rdb$db_key = x'{row.Key}'");

    private long Repair(Database database, string table, string[] columns, long before)
    {
        long changed = 0;
        var encodings = columns.Select(column => _charsets.For(Readable(table), Readable(column))!).ToArray();
        // The rows are changed while they are read. A changed row keeps its place, so none comes twice.
        using var rows = database.Query($"select rdb$db_key, {string.Join(", ", columns.Select(Sql.Quote))} from {Sql.Quote(table)}");
        while (rows.Read())
        {
            // All of a row in one statement: a check constraint looks at the whole row.
            var texts = new List<(string Column, byte[] Text)>();
            for (var i = 0; i < columns.Length; i++)
            {
                if (rows.IsNull(i + 1)) continue;
                var text = rows.Columns[i + 1].Type switch
                {
                    SqlType.Blob => database.ReadBlob(rows.BlobId(i + 1)),
                    SqlType.Text => rows.Bytes(i + 1).TrimEnd((byte)' ').ToArray(),
                    _ => rows.Bytes(i + 1).ToArray(),
                };
                if (!TextRepair.IsValidUtf8(text) && TextRepair.JoinHalves(text) is null) texts.Add((columns[i], Encoding.UTF8.GetBytes(encodings[i].GetString(text))));
            }
            if (texts.Count == 0) continue;
            var key = Convert.ToHexString(rows.Bytes(0));
            var length = texts.Sum(text => text.Text.Length);
            bool IsLong(byte[] text) => length > LongestLiteral && text.Length > 100;
            try
            {
                database.Execute($"update {Sql.Quote(table)} set {string.Join(", ", texts.Select(text => $"{Sql.Quote(text.Column)} = {(IsLong(text.Text) ? "cast(? as blob sub_type text character set utf8)" : $"_utf8 x'{Convert.ToHexString(text.Text)}'")}"))} where rdb$db_key = x'{key}'",
                    texts.Where(text => IsLong(text.Text)).Select(text => database.CreateBlob(text.Text)).ToArray());
            }
            catch (FirebirdException error)
            {
                var samples = texts.Select(text => $"{Readable($"{table}.{text.Column}")}: {TextRepair.Lenient(text.Text.AsSpan(0, Math.Min(text.Text.Length, 80)))}");
                throw new FirebirdException($"This text could not be corrected. {string.Join(", ", samples)}{Environment.NewLine}{error.Message}", error.Code);
            }
            if (++changed % 5000 == 0) progress("repairing text", before + changed);
        }
        return changed;
    }
}
