using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Workers;

/// <summary>
/// Letters that Firebird keeps as two halves in a UNICODE_FSS column, such as emoji. No gbak restores those. So they are
/// put together in the working copy, and stored in the new database once more, by an engine that then splits them again.
/// </summary>
/// <remarks>
/// shortcut: a column that holds both split and whole ones, which only a program that writes raw bytes can make, has them
/// all split afterwards, and the comparison then says so. Keep a list of the rows when somebody has such a database.
/// </remarks>
internal sealed class SplitLetters(WorkerRequest request, Action<string, long> progress)
{
    /// <summary>A longer literal would not fit in a statement.</summary>
    private const int LongestLiteral = 10_000;

    private const int UnicodeFss = 3;

    private readonly bool _join = request.Task == WorkerTask.JoinLetters;

    public long Run()
    {
        long changed = 0;
        using var database = new Database(request.Database, request.User, request.Password, writable: true);
        // The names are UTF-8 by now, and a NONE connection takes them as bytes.
        foreach (var names in request.Lines.Select(line => line.Split(WorkerRequest.Separator).Select(name => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name))).ToArray()))
        {
            var triggers = new List<string>();
            using (var rows = database.Query($"select rdb$trigger_name from rdb$triggers where rdb$relation_name = {Sql.Text(names[0])} and coalesce(rdb$system_flag, 0) = 0 and coalesce(rdb$trigger_inactive, 0) = 0"))
                while (rows.Read()) triggers.Add(rows.RawName(0));
            // This is not a change by a user: nothing may be logged, stamped or refused.
            Switch("inactive");
            changed += Rewrite(database, names[0], names[1..], changed);
            database.Commit();
            Switch("active");

            void Switch(string state)
            {
                foreach (var trigger in triggers) database.Execute($"alter trigger {Sql.Quote(trigger)} {state}");
                database.Commit();
            }
        }
        return changed;
    }

    private long Rewrite(Database database, string table, string[] names, long before)
    {
        long changed = 0;
        var columns = names.Select(name =>
        {
            using var rows = database.Query($"""
                select f.rdb$character_set_id, f.rdb$field_type, f.rdb$field_length from rdb$relation_fields rf join rdb$fields f on f.rdb$field_name = rf.rdb$field_source
                where rf.rdb$relation_name = {Sql.Text(table)} and rf.rdb$field_name = {Sql.Text(name)}
                """);
            rows.Read();
            return (Name: Sql.Quote(name), IsOld: rows.Number(0) == UnicodeFss, IsChar: rows.Number(1) == 14, Select: Sql.Raw(name, (int)rows.Number(0), (int)rows.Number(1), (int)rows.Number(2)));
        }).Where(column => _join || column.IsOld).ToArray(); // what was joined in a UTF8 column is right as it is
        if (columns.Length == 0) return 0;

        // The rows are changed while they are read. A changed row keeps its place, so none comes twice.
        using var rows = database.Query($"select rdb$db_key, {string.Join(", ", columns.Select(column => column.Select))} from {Sql.Quote(table)}");
        while (rows.Read())
        {
            var values = new List<string>();
            var blobs = new List<byte[]>();
            for (var i = 0; i < columns.Length; i++)
            {
                if (rows.IsNull(i + 1)) continue;
                var text = rows.Columns[i + 1].Type == SqlType.Blob ? database.ReadBlob(rows.BlobId(i + 1)) : rows.Bytes(i + 1).ToArray();
                if (_join) text = TextRepair.JoinHalves(text);
                else if (text.AsSpan().IndexOfAnyInRange((byte)0xF0, (byte)0xF4) < 0) text = null;
                if (text is null) continue;
                if (columns[i].IsChar) text = text.AsSpan().TrimEnd((byte)' ').ToArray(); // padded for more letters than fit
                // Named as the old set, the bytes go in as they are. Named as UTF8, the engine splits them.
                var charset = _join && columns[i].IsOld ? "unicode_fss" : "utf8";
                if (text.Length <= LongestLiteral / columns.Length) values.Add($"{columns[i].Name} = _{charset} x'{Convert.ToHexString(text)}'");
                else
                {
                    values.Add($"{columns[i].Name} = cast(? as blob sub_type text character set {charset})");
                    blobs.Add(text);
                }
            }
            if (values.Count == 0) continue;
            // All of a row in one statement: a check constraint looks at the whole row.
            try { database.Execute($"update {Sql.Quote(table)} set {string.Join(", ", values)} where rdb$db_key = x'{Convert.ToHexString(rows.Bytes(0))}'", blobs.Select(blob => database.CreateBlob(blob)).ToArray()); }
            catch (FirebirdException error)
            {
                throw new FirebirdException($"A row of {TextRepair.Lenient(Encoding.Latin1.GetBytes(table))} with letters such as emoji could not be stored.{Environment.NewLine}{error.Message}", error.Code);
            }
            if (++changed % 5000 == 0) progress("letters such as emoji", before + changed);
        }
        return changed;
    }
}
