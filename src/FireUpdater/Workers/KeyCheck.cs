using System.Text;
using FireUpdater.Firebird;
using FireUpdater.Verify;

namespace FireUpdater.Workers;

/// <summary>
/// Finds rows that break a unique or foreign key. A damaged index lets them in, and the new Firebird only notices when it
/// builds the index, at the end of a long restore.
/// </summary>
/// <remarks>
/// shortcut: values that are the same only to the newer Unicode version of a UNICODE collation, such as Ⱥ and ⱥ, are only
/// noticed after the restore, when the new Firebird cannot build the index and the result is called not identical. Try the
/// keys in the trial database if anyone ever meets them. An expression that the old engine cannot use here is left to that too.
/// </remarks>
internal sealed class KeyCheck(WorkerRequest request, Action<string, long> progress)
{
    private const int Shown = 20;

    /// <param name="IsWanted">The new database will have it. A correction of text switches indexes off until then.</param>
    /// <param name="HasIndex">It can be used now.</param>
    /// <param name="Columns">Or the one expression of an index that is calculated.</param>
    private sealed record Key(string Table, string? Parent, bool Unique, bool IsWanted, bool HasIndex, bool IsCalculated, List<string> Columns)
    {
        public List<string> Selected => IsCalculated ? Columns : Columns.ConvertAll(Sql.Quote);
    }

    public List<BrokenKey> Run()
    {
        Database Open() => new(request.Database, request.User, request.Password);
        var keys = new Dictionary<string, Key>(StringComparer.Ordinal);
        using (var database = Open())
        using (var rows = database.Query("""
            select i.rdb$index_name, i.rdb$relation_name, i.rdb$foreign_key, coalesce(i.rdb$unique_flag, 0), coalesce(i.rdb$index_inactive, 0), s.rdb$field_name, i.rdb$expression_source
            from rdb$indices i left join rdb$index_segments s on s.rdb$index_name = i.rdb$index_name
            where coalesce(i.rdb$system_flag, 0) = 0 and (s.rdb$field_name is not null or i.rdb$expression_source is not null) order by i.rdb$index_name, s.rdb$field_position
            """))
            while (rows.Read())
            {
                if (!keys.TryGetValue(rows.RawName(0), out var key))
                    keys[rows.RawName(0)] = key = new Key(rows.RawName(1), rows.IsNull(2) ? null : rows.RawName(2), rows.Number(3) == 1, !request.Lines.Contains(Display(rows.RawName(0))), rows.Number(4) == 0, rows.IsNull(5), []);
                // Firebird 2.0 cannot make a VARCHAR of a blob.
                key.Columns.Add(key.IsCalculated ? Encoding.Latin1.GetString(database.ReadBlob(rows.BlobId(6))) : rows.RawName(5));
            }

        var broken = new List<BrokenKey>();
        Parallel.ForEach(keys.Values.Where(key => key.IsWanted), new ParallelOptions { MaxDegreeOfParallelism = request.Threads }, Open, (key, _, database) =>
        {
            progress($"keys of {Display(key.Table)}", 0);
            try { if (key.Unique) Add(database, key, null, Duplicates(key)); }
            catch (FirebirdException) when (key.IsCalculated) { }
            // Without an active index on the other side this would read that whole table for every row.
            if (key.Parent is { } name && keys.TryGetValue(name, out var parent) && parent.HasIndex && HasOrphans(database, key, parent)) Add(database, key, parent, Orphans(key, parent));
            return database;
        }, database => database.Dispose());
        return broken.OrderBy(key => key.Table, StringComparer.Ordinal).ThenBy(key => key.Parent, StringComparer.Ordinal).ThenBy(key => key.Columns[0], StringComparer.Ordinal).ToList();

        void Add(Database database, Key key, Key? parent, string sql)
        {
            using var rows = database.Query(sql);
            var values = new List<string>();
            while (rows.Read())
                values.Add($"{string.Join(", ", key.Columns.Select((column, i) => $"{Display(column)} = {rows.Text(i) ?? "NULL"}"))}: {Words.Count(rows.Number(key.Columns.Count), "row")}");
            if (values.Count > Shown) values[Shown] = "and more";
            if (values.Count == 0) return;
            lock (broken) broken.Add(new BrokenKey(Display(key.Table), key.Columns.Select(Display).ToList(), parent is null ? null : Display(parent.Table), values));
        }
    }

    /// <summary>Not through the index, which is what may be wrong. Rows where the whole key is NULL may repeat.</summary>
    private static string Duplicates(Key key)
    {
        var columns = string.Join(", ", key.Selected);
        return $"select first {Shown + 1} {columns}, count(*) from {Sql.Quote(key.Table)} where {string.Join(" or ", key.Selected.Select(column => $"{column} is not null"))} "
            + $"group by {columns} having count(*) > 1 plan ({Sql.Quote(key.Table)} natural)";
    }

    /// <summary>
    /// Counts the rows that have a parent, by sorting both tables instead of looking up each row, which takes ten times as
    /// long. It needs no index either, so a damaged one cannot hide a parent.
    /// </summary>
    private static bool HasOrphans(Database database, Key key, Key parent)
    {
        var all = database.Scalar($"select count(*) from {Sql.Quote(key.Table)} where {string.Join(" and ", key.Columns.Select(column => $"{Sql.Quote(column)} is not null"))}");
        return all != database.Scalar($"select count(*) from {Sql.Quote(key.Table)} c join {Sql.Quote(parent.Table)} p on {Matches(parent, "c", i => Sql.Quote(key.Columns[i]))} plan merge (sort (c natural), sort (p natural))");
    }

    private static string Matches(Key parent, string row, Func<int, string> column) => string.Join(" and ", parent.Columns.Select((name, i) => $"p.{Sql.Quote(name)} = {row}.{column(i)}"));

    /// <summary>What the parent's index does not know is looked up once more without it: that index may be the damaged one.</summary>
    private static string Orphans(Key key, Key parent)
    {
        var columns = key.Columns.Select(column => $"c.{Sql.Quote(column)}").ToList();
        return $"select d.* from (select first {Shown + 1} {string.Join(", ", columns.Select((column, i) => $"{column} as k{i}"))}, count(*) as n from {Sql.Quote(key.Table)} c "
            + $"where {string.Join(" and ", columns.Select(column => $"{column} is not null"))} and not exists (select 1 from {Sql.Quote(parent.Table)} p where {Matches(parent, "c", i => Sql.Quote(key.Columns[i]))}) "
            + $"group by {string.Join(", ", columns)}) d where not exists (select 1 from {Sql.Quote(parent.Table)} p where {Matches(parent, "d", i => $"k{i}")} plan (p natural))";
    }

    private readonly Encoding? _encoding = request.NameCharset is { } name ? TextRepair.ForCharset(name) : null;

    private string Display(string raw) => FingerprintReader.Display(raw, _encoding, request.OnlyWrongText);
}
