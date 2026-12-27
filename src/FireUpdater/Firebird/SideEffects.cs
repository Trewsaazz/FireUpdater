using System.Text;
using System.Text.RegularExpressions;

namespace FireUpdater.Firebird;

/// <summary>
/// What in a database can change it although it is only read. Raising a generator is never undone, not even by a
/// transaction that may only read, and code can do it, or write in a transaction of its own. On a server the original
/// itself is read, so nothing of this may run there. A copy in a file is made read-only first, and can run everything.
/// </summary>
internal sealed partial class SideEffects
{
    // Kinds of objects in RDB$DEPENDENCIES.
    private const int Table = 0, View = 1, Trigger = 2, Computed = 3, Domain = 4, Procedure = 5, Generator = 14, Function = 15, PackageHeader = 18, PackageBody = 19;

    private readonly HashSet<(int Kind, string Name)> _objects = [];
    private readonly HashSet<string> _tables = [];

    public SideEffects(Database database)
    {
        const byte isReadOnly = 63;
        if (database.Info(isReadOnly) != 0) return;

        var computed = ComputedColumns(database);

        var written = new HashSet<(int, string)>();
        var uses = new List<((int, string) Object, (int, string) Used)>();
        using (var rows = database.Query($"select rdb$dependent_type, rdb$dependent_name, rdb$depended_on_type, rdb$depended_on_name, rdb$field_name from rdb$dependencies where rdb$dependent_type in ({Trigger}, {Computed}, {Domain}, {Function})"))
            while (rows.Read())
            {
                var item = ((int)rows.Number(0), rows.RawName(1));
                var (kind, name) = (rows.Number(2), rows.RawName(3));
                written.Add(item);
                if (kind is View or Procedure or Generator or PackageHeader or PackageBody) _objects.Add(item);
                else if (kind == Function) uses.Add((item, (Function, name)));
                else if (kind == Table && !rows.IsNull(4) && computed.TryGetValue((name, rows.RawName(4)), out var source)) uses.Add((item, (Computed, source)));
            }

        // The text too: 2.0 does not write down what the rule of a domain depends on.
        List<(int Kind, string Sql)> texts =
        [
            (Trigger, "select rdb$trigger_name, rdb$trigger_source from rdb$triggers where rdb$trigger_source is not null"),
            (Computed, "select rdb$field_name, rdb$computed_source from rdb$fields where rdb$computed_source is not null"),
            (Domain, "select rdb$field_name, rdb$validation_source from rdb$fields where rdb$validation_source is not null"),
        ];
        // Functions of the database's own came with 3.0. Those of a library cannot reach the database.
        if (database.Scalar("select count(*) from rdb$relation_fields where rdb$relation_name = 'RDB$FUNCTIONS' and rdb$field_name = 'RDB$FUNCTION_SOURCE'") != "0")
            texts.Add((Function, "select rdb$function_name, rdb$function_source from rdb$functions where rdb$module_name is null and rdb$package_name is null"));
        foreach (var (kind, sql) in texts)
        {
            using var rows = database.Query(sql);
            while (rows.Read())
            {
                var item = (kind, rows.RawName(0));
                var text = rows.IsNull(1) ? null : Encoding.Latin1.GetString(database.ReadBlob(rows.BlobId(1)));
                // From what a query reads is not known here, and it can be a procedure.
                if (text is null || Raises().IsMatch(text) || !written.Contains(item) && Selects().IsMatch(text)) _objects.Add(item);
            }
        }

        for (var before = -1; before != _objects.Count;)
        {
            before = _objects.Count;
            _objects.UnionWith(uses.Where(use => _objects.Contains(use.Used)).Select(use => use.Object));
        }
        _tables.UnionWith(computed.Where(column => _objects.Contains((Computed, column.Value))).Select(column => column.Key.Table));
    }

    /// <summary>With the domain that Firebird made for each, which is their name in RDB$DEPENDENCIES.</summary>
    public static Dictionary<(string Table, string Column), string> ComputedColumns(Database database)
    {
        var computed = new Dictionary<(string Table, string Column), string>();
        using var rows = database.Query("select rf.rdb$relation_name, rf.rdb$field_name, rf.rdb$field_source from rdb$relation_fields rf join rdb$fields f on f.rdb$field_name = rf.rdb$field_source where f.rdb$computed_blr is not null");
        while (rows.Read()) computed[(rows.RawName(0), rows.RawName(1))] = rows.RawName(2);
        return computed;
    }

    /// <summary>Whether calculating a computed column of this table can change the database.</summary>
    public bool InColumnsOf(string table) => _tables.Contains(table);

    public bool InTrigger(string name) => _objects.Contains((Trigger, name));
    public bool InDomain(string name) => _objects.Contains((Domain, name));

    [GeneratedRegex(@"\b(GEN_ID|NEXT\s+VALUE|AUTONOMOUS|EXECUTE\s+STATEMENT)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Raises();

    [GeneratedRegex(@"\bSELECT\b", RegexOptions.IgnoreCase)]
    private static partial Regex Selects();
}
