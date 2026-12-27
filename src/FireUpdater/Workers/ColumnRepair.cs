using System.Text;

namespace FireUpdater.Workers;

/// <summary>
/// Changes how columns of a working copy are declared, so that the new Firebird takes what the old one let into them:
/// accented letters in ASCII, more letters than declared in UNICODE_FSS, and formulas that need a missing library. The rows are not touched. Each line has a
/// domain, which a column without one has too, and what to set in RDB$FIELDS.
/// </summary>
/// <remarks>The engine refuses to change a column of a key, so keys are taken off meanwhile. The new Firebird builds them.</remarks>
internal sealed class ColumnRepair(WorkerRequest request) : CatalogRepair(request)
{
    public int Run()
    {
        using var database = Open();
        ReadTables(database);
        // The names are UTF-8 by now, and a NONE connection takes them as bytes.
        var changes = Request.Lines.Select(line => line.Split(WorkerRequest.Separator)).Select(line => (Domain: Sql.Text(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(line[0]))), Set: line[1])).ToList();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var domain in changes.Select(change => change.Domain).Distinct())
        {
            using var rows = database.Query($"select rdb$relation_name from rdb$relation_fields where rdb$field_source = {domain}");
            while (rows.Read()) tables.Add(rows.RawName(0));
        }
        var keys = TakeOffConstraints(database, constraint => tables.Contains(constraint.Main.Text("RDB$RELATION_NAME")) && constraint.Main.Text("RDB$INDEX_NAME") != "");
        database.Commit();
        foreach (var (domain, set) in changes)
        {
            database.Execute($"update rdb$fields set {set} where rdb$field_name = {domain}");
            // What another formula used. The engine only keeps this up to date for its own commands.
            if (set.StartsWith("rdb$computed_blr", StringComparison.Ordinal)) database.Execute($"delete from rdb$dependencies where rdb$dependent_type = 3 and rdb$dependent_name = {domain}");
        }
        database.Commit();
        PutBack(keys, inactive: true);
        return changes.Count;
    }
}
