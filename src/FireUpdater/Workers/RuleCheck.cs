using System.Text;
using System.Text.RegularExpressions;
using FireUpdater.Firebird;
using FireUpdater.Verify;

namespace FireUpdater.Workers;

/// <summary>Finds rows that break a CHECK. Firebird applies a new one only to what is written afterwards.</summary>
internal sealed partial class RuleCheck(WorkerRequest request, Action<string, long> progress)
{
    private const int Shown = 20;

    private sealed record Rule(string Table, string Text, string Condition);

    public List<BrokenRule> Run()
    {
        Database Open()
        {
            var database = new Database(request.Database, request.User, request.Password);
            database.Dialect = (int)database.Info(62);
            return database;
        }
        List<Rule> rules;
        Dictionary<string, List<string>> keys = new(StringComparer.Ordinal);
        using (var database = Open())
        {
            rules = ReadRules(database);
            using var rows = database.Query("""
                select c.rdb$relation_name, s.rdb$field_name from rdb$relation_constraints c join rdb$index_segments s on s.rdb$index_name = c.rdb$index_name
                where c.rdb$constraint_type = 'PRIMARY KEY' order by c.rdb$relation_name, s.rdb$field_position
                """);
            while (rows.Read())
            {
                if (!keys.TryGetValue(rows.RawName(0), out var columns)) keys[rows.RawName(0)] = columns = [];
                columns.Add(rows.RawName(1));
            }
        }

        var broken = new List<BrokenRule>();
        Parallel.ForEach(rules.GroupBy(rule => rule.Table), new ParallelOptions { MaxDegreeOfParallelism = request.Threads }, Open, (table, _, database) =>
        {
            progress($"rules of {Display(table.Key)}", 0);
            foreach (var rule in Suspects(database, table.Key, [.. table]))
            {
                BrokenRule found;
                try { found = new BrokenRule(Display(rule.Table), Display(rule.Text), Rows(database, rule, keys.GetValueOrDefault(rule.Table, []))); }
                catch (FirebirdException error) { found = new BrokenRule(Display(rule.Table), Display(rule.Text), [], error.Message.ReplaceLineEndings(" ")); }
                lock (broken) broken.Add(found);
            }
            return database;
        }, database => database.Dispose());
        return broken.OrderBy(rule => rule.Table, StringComparer.Ordinal).ThenBy(rule => rule.Rule, StringComparer.Ordinal).ToList();
    }

    private static List<Rule> ReadRules(Database database)
    {
        var rules = new List<Rule>();
        var effects = new SideEffects(database);
        // Each CHECK of a table is kept as two triggers with the same text: before insert (1) and before update.
        Read("""
            select c.rdb$relation_name, t.rdb$trigger_source, t.rdb$trigger_name from rdb$relation_constraints c
            join rdb$check_constraints k on k.rdb$constraint_name = c.rdb$constraint_name
            join rdb$triggers t on t.rdb$trigger_name = k.rdb$trigger_name
            where c.rdb$constraint_type = 'CHECK' and t.rdb$trigger_type = 1 and t.rdb$trigger_source is not null
            """, 1, rows => effects.InTrigger(rows.RawName(2)), (rows, text) => new Rule(rows.RawName(0), text, text));
        Read("""
            select rf.rdb$relation_name, rf.rdb$field_name, f.rdb$validation_source, f.rdb$field_name from rdb$relation_fields rf
            join rdb$fields f on f.rdb$field_name = rf.rdb$field_source
            join rdb$relations r on r.rdb$relation_name = rf.rdb$relation_name
            where coalesce(r.rdb$system_flag, 0) = 0 and r.rdb$view_blr is null and r.rdb$external_file is null
                and f.rdb$validation_source is not null and f.rdb$computed_blr is null and coalesce(f.rdb$dimensions, 0) = 0
            """, 2, rows => effects.InDomain(rows.RawName(3)), (rows, text) => new Rule(rows.RawName(0), $"{text} of {rows.RawName(1)}", ValueWord().Replace(text, match =>
                match.Value.Equals("value", StringComparison.OrdinalIgnoreCase) ? Sql.Name(rows.RawName(1), database.Dialect) : match.Value)));
        return rules;

        void Read(string sql, int source, Func<Database.Statement, bool> canChange, Func<Database.Statement, string, Rule> make)
        {
            using var rows = database.Query(sql);
            while (rows.Read())
                if (!canChange(rows)) rules.Add(make(rows, CheckWord().Replace(Encoding.Latin1.GetString(database.ReadBlob(rows.BlobId(source))).Trim(), "")));
        }
    }

    /// <summary>The rules some row breaks, in one pass over the table. Rules that cannot be tried together are tried alone.</summary>
    private static List<Rule> Suspects(Database database, string table, List<Rule> rules)
    {
        try
        {
            using var rows = database.Query($"select {string.Join(", ", rules.Select(rule => $"sum(case when not ({rule.Condition}\n) then 1 else 0 end)"))} from {Sql.Name(table, database.Dialect)}");
            return rows.Read() ? rules.Where((_, i) => rows.Number(i) > 0).ToList() : [];
        }
        catch (FirebirdException) { return rules.Count > 1 ? rules.SelectMany(rule => Suspects(database, table, [rule])).ToList() : rules; }
    }

    private List<string> Rows(Database database, Rule rule, List<string> key)
    {
        var from = $"from {Sql.Name(rule.Table, database.Dialect)} where not ({rule.Condition}\n)";
        var result = new List<string>();
        if (key.Count > 0)
        {
            using var rows = database.Query($"select first {Shown} {string.Join(", ", key.Select(column => Sql.Name(column, database.Dialect)))} {from}");
            while (rows.Read()) result.Add(string.Join(", ", key.Select((column, i) => $"{Display(column)} = {rows.Text(i)}")));
        }
        var count = long.Parse(database.Scalar($"select count(*) {from}")!);
        if (count > result.Count) result.Add($"{Words.Count(count, "row")} in total");
        return result;
    }

    [GeneratedRegex(@"^\s*check\s*", RegexOptions.IgnoreCase)]
    private static partial Regex CheckWord();

    /// <summary>The word VALUE, and before it everything in which that word means something else.</summary>
    [GeneratedRegex("""'[^']*'|"[^"]*"|/\*.*?\*/|--[^\n]*|(?<![\w$])value(?![\w$])""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ValueWord();

    private readonly Encoding? _encoding = request.NameCharset is { } name ? TextRepair.ForCharset(name) : null;

    private string Display(string raw) => FingerprintReader.Display(raw, _encoding, request.OnlyWrongText);
}
