namespace FireUpdater.Workers;

/// <summary>
/// Takes the Unicode collations of a working copy over to the version of the ICU library that is here. The database notes
/// the one it was made with, on Linux often another, and the engine then reads no table that uses such a collation.
/// </summary>
internal sealed class CollationRepair(WorkerRequest request) : CatalogRepair(request)
{
    public int Run()
    {
        if (!Request.Engine.StartsWith('2'))
        {
            // What gfix -icu does, but without starting a trigger.
            using var reset = new Firebird.Database(Request.Database, Request.User, Request.Password, writable: true, resetIcu: true);
            return 0;
        }
        // 2.5 has no command for it. Without a version it takes its own.
        using var database = Open();
        var collations = new List<(string Name, string Attributes)>();
        using (var rows = database.Query("select rdb$collation_name, cast(rdb$specific_attributes as varchar(8000)) from rdb$collations where rdb$specific_attributes containing '-VERSION='"))
            while (rows.Read()) collations.Add((rows.RawName(0), rows.Text(1)!));
        foreach (var (name, attributes) in collations)
        {
            var others = string.Join(';', attributes.Split(';').Where(part => !part.Contains("-VERSION=", StringComparison.Ordinal)));
            database.Execute($"update rdb$collations set rdb$specific_attributes = {(others == "" ? "null" : Sql.Text(others))} where rdb$collation_name = {Sql.Text(name)}");
        }
        database.Commit();
        return collations.Count;
    }
}
