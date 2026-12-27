namespace FireUpdater.Workers;

/// <summary>
/// Takes the character set off every column of a working copy that is in ASCII, because some hold accented letters. The
/// new Firebird refuses those, and without a character set it keeps and compares the bytes as the old one did. All
/// columns, because views and foreign keys bring them together. The rows are not touched.
/// </summary>
/// <remarks>The engine refuses to change a column of a key, so keys are taken off meanwhile. The new Firebird builds them.</remarks>
internal sealed class AsciiRepair(WorkerRequest request) : CatalogRepair(request)
{
    private const string Columns = $"rdb$relation_fields c join rdb$relations t on t.rdb$relation_name = c.rdb$relation_name and coalesce(t.rdb$system_flag, 0) = 0";

    public int Run()
    {
        using var database = Open();
        ReadTables(database);
        var tables = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = database.Query($"select distinct c.rdb$relation_name from {Columns} join rdb$fields f on f.rdb$field_name = c.rdb$field_source where f.rdb$character_set_id = 2"))
            while (rows.Read()) tables.Add(rows.RawName(0));
        var keys = TakeOffConstraints(database, constraint => tables.Contains(constraint.Main.Text("RDB$RELATION_NAME")) && constraint.Main.Text("RDB$INDEX_NAME") != "");
        database.Commit();
        database.Execute($"update rdb$fields f set f.rdb$character_set_id = 0 where f.rdb$character_set_id = 2 and exists (select * from {Columns} where c.rdb$field_source = f.rdb$field_name)");
        database.Commit();
        PutBack(keys, inactive: true);
        return tables.Count;
    }
}
