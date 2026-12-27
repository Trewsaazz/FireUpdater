using System.Text;
using System.Text.RegularExpressions;
using FireUpdater.Firebird;

namespace FireUpdater.Workers;

/// <summary>
/// Compiles every piece of stored code again on an empty copy of the upgraded database. A restore copies the compiled
/// form and never does this, so code that uses a word reserved since then keeps running but cannot be edited.
/// Every attempt is rolled back.
/// </summary>
internal sealed partial class Compiler(WorkerRequest request, Action<string, long> progress)
{
    private const string Probe = "FU$PROBE";
    private readonly List<CompileError> _errors = [];
    private readonly List<string> _hidden = [], _timeText = [];
    private int _checked;

    public CompileResult Run()
    {
        using var database = new Database(request.Database, request.User, request.Password, "UTF8", writable: true);
        var dialect = (int)database.Info(62);
        database.Dialect = dialect;
        string Name(string name) => Sql.Name(name, dialect);

        // Everything is read first: the attempts below roll back the transaction the queries run in.
        var work = new List<(string Item, string? Source, Func<string, string> Statement)>();

        foreach (var row in Read(database, "select rdb$trigger_name, rdb$trigger_source from rdb$triggers where coalesce(rdb$system_flag, 0) = 0 and rdb$engine_name is null and rdb$trigger_name not in (select rdb$trigger_name from rdb$check_constraints where rdb$trigger_name is not null)"))
            work.Add(($"trigger {row[0]}", row[1], source => $"alter trigger {Name(row[0]!)} {source}"));

        foreach (var row in Read(database, "select rdb$procedure_name, rdb$procedure_source from rdb$procedures where coalesce(rdb$system_flag, 0) = 0 and rdb$package_name is null and rdb$engine_name is null"))
        {
            var parameters = Read(database, $"select rdb$parameter_name, rdb$parameter_type, rdb$field_source, rdb$default_source from rdb$procedure_parameters where rdb$procedure_name = {Sql.Text(row[0]!)} and rdb$package_name is null order by rdb$parameter_type, rdb$parameter_number");
            string List(string type) => string.Join(", ", parameters.Where(p => p[1] == type).Select(p => $"{Name(p[0]!)} {Name(p[2]!)} {p[3]}"));
            var inputs = List("0");
            var outputs = List("1");
            work.Add(($"procedure {row[0]}", row[1], source => $"create procedure {Name(Probe)} {(inputs == "" ? "" : $"({inputs})")} {(outputs == "" ? "" : $"returns ({outputs})")} as {source}"));
        }

        foreach (var row in Read(database, "select rdb$function_name, rdb$function_source, rdb$return_argument from rdb$functions where coalesce(rdb$system_flag, 0) = 0 and rdb$package_name is null and rdb$engine_name is null and rdb$module_name is null"))
        {
            var arguments = Read(database, $"select rdb$argument_name, rdb$argument_position, rdb$field_source, rdb$default_source from rdb$function_arguments where rdb$function_name = {Sql.Text(row[0]!)} and rdb$package_name is null order by rdb$argument_position");
            var inputs = string.Join(", ", arguments.Where(a => a[1] != row[2]).Select(a => $"{Name(a[0]!)} {Name(a[2]!)} {a[3]}"));
            var returns = arguments.Single(a => a[1] == row[2])[2]!;
            work.Add(($"function {row[0]}", row[1], source => $"create function {Name(Probe)} ({inputs}) returns {Name(returns)} as {source}"));
        }

        foreach (var row in Read(database, "select rdb$package_name, rdb$package_header_source, rdb$package_body_source from rdb$packages where coalesce(rdb$system_flag, 0) = 0"))
        {
            work.Add(($"package {row[0]}", row[1], source => $"alter package {Name(row[0]!)} as {source}"));
            work.Add(($"package body {row[0]}", row[2], source => $"recreate package body {Name(row[0]!)} as {source}"));
        }

        foreach (var row in Read(database, "select rdb$relation_name, rdb$view_source from rdb$relations where coalesce(rdb$system_flag, 0) = 0 and rdb$view_blr is not null"))
        {
            var columns = Read(database, $"select rdb$field_name from rdb$relation_fields where rdb$relation_name = {Sql.Text(row[0]!)} order by rdb$field_position");
            work.Add(($"view {row[0]}", row[1], source => $"create view {Name(Probe)} ({string.Join(", ", columns.Select(c => Name(c[0]!)))}) as {source}"));
        }

        foreach (var row in Read(database, "select rf.rdb$relation_name, rf.rdb$field_name, f.rdb$computed_source from rdb$relation_fields rf join rdb$fields f on f.rdb$field_name = rf.rdb$field_source join rdb$relations r on r.rdb$relation_name = rf.rdb$relation_name where coalesce(r.rdb$system_flag, 0) = 0 and r.rdb$view_blr is null and f.rdb$computed_blr is not null"))
            work.Add(($"computed column {row[0]}.{row[1]}", row[2], source => $"alter table {Name(row[0]!)} add {Name(Probe)} computed by {source}"));

        foreach (var row in Read(database, "select c.rdb$relation_name, c.rdb$constraint_name, t.rdb$trigger_source from rdb$relation_constraints c join rdb$check_constraints k on k.rdb$constraint_name = c.rdb$constraint_name join rdb$triggers t on t.rdb$trigger_name = k.rdb$trigger_name where c.rdb$constraint_type = 'CHECK' and t.rdb$trigger_type = 1"))
            work.Add(($"check {row[1]} on {row[0]}", row[2], source => $"alter table {Name(row[0]!)} add constraint {Name(Probe)} {source}"));

        foreach (var row in Read(database, "select rdb$index_name, rdb$relation_name, rdb$expression_source from rdb$indices where coalesce(rdb$system_flag, 0) = 0 and rdb$expression_blr is not null"))
            work.Add(($"index {row[0]}", row[2], source => $"create index {Name(Probe)} on {Name(row[1]!)} computed by {source}"));

        foreach (var (item, source, statement) in work)
        {
            if (string.IsNullOrWhiteSpace(source)) { _hidden.Add(item); continue; } // the vendor removed the source on purpose
            if (TimeInText().IsMatch(source)) _timeText.Add(item);
            _checked++;
            progress(item, _checked);
            try { database.Execute(statement(source)); }
            catch (FirebirdException error) { _errors.Add(new CompileError(item, Reason(error.Message))); }
            database.Rollback();
        }
        return new CompileResult(_errors, _hidden, _timeText);
    }

    /// <summary>Without what the engine says around the reason, which names our attempt and not the user's code.</summary>
    internal static string Reason(string message)
    {
        var lines = message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(line => !Wrapping().IsMatch(line)).ToList();
        return lines.Count == 0 ? message : string.Join(Environment.NewLine, lines);
    }

    [GeneratedRegex(@"^(unsuccessful metadata update|(CREATE|ALTER|RECREATE) .* failed|Dynamic SQL Error|SQL error code = -\d+)$")]
    private static partial Regex Wrapping();

    /// <summary>The time joined to text or cast to text. Assigned to a column or a variable it stays what it was.</summary>
    [GeneratedRegex(@"\|\|\s*CURRENT_TIME(STAMP)?\b|\bCURRENT_TIME(STAMP)?\s*(\(\s*\d\s*\)\s*)?\|\||\bCAST\s*\(\s*CURRENT_TIME(STAMP)?\s*(\(\s*\d\s*\)\s*)?AS\s+(VAR)?CHAR", RegexOptions.IgnoreCase)]
    private static partial Regex TimeInText();

    private static List<string?[]> Read(Database database, string sql)
    {
        var result = new List<string?[]>();
        using var rows = database.Query(sql);
        while (rows.Read())
            result.Add(Enumerable.Range(0, rows.Columns.Length).Select(i =>
                rows.IsNull(i) ? null : rows.Columns[i].Type == SqlType.Blob ? TextRepair.Lenient(database.ReadBlob(rows.BlobId(i))) : rows.Text(i)).ToArray());
        return result;
    }
}
