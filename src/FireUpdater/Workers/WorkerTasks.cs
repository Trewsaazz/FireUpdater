using System.Text;
using FireUpdater.Firebird;
using FireUpdater.Verify;

namespace FireUpdater.Workers;

/// <summary>The tasks a worker can do.</summary>
internal static class WorkerTasks
{
    public static object Run(WorkerRequest request, Action<string, long> progress) => request.Task switch
    {
        WorkerTask.Fingerprint => new FingerprintReader(request, progress).Read(),
        WorkerTask.Identify => Identify(request),
        WorkerTask.ServerVersion => Database.ServerVersion(request.Database, request.User ?? "SYSDBA", request.Password ?? ""),
        WorkerTask.Compile => new Compiler(request, progress).Run(),
        WorkerTask.ReservedNames => ReservedNames(request),
        WorkerTask.Rows => Rows(request),
        WorkerTask.Execute => Execute(request),
        WorkerTask.Users => AccountReader.Read(request),
        WorkerTask.ServerUsers => new Accounts(Database.ServerUsers(request.Database, request.User ?? "SYSDBA", request.Password ?? ""), []),
        WorkerTask.RepairNames => new NameRepair(request).Run(),
        WorkerTask.RepairText => new TableTextRepair(request, progress).Run(),
        WorkerTask.JoinLetters or WorkerTask.SplitLetters => new SplitLetters(request, progress).Run(),
        WorkerTask.BrokenKeys => new KeyCheck(request, progress).Run(),
        WorkerTask.BrokenRules => new RuleCheck(request, progress).Run(),
        _ => throw new ArgumentOutOfRangeException(nameof(request)),
    };

    private static Identity Identify(WorkerRequest request)
    {
        using var database = new Database(request.Database, request.User, request.Password);
        var others = new List<string>();
        var hasMonitoring = database.Scalar("select count(*) from rdb$relations where rdb$relation_name = 'MON$ATTACHMENTS'") != "0";
        if (hasMonitoring)
        {
            // From 3.0 on the engine's own background workers are listed too, marked as system attachments.
            var system = database.Scalar("select count(*) from rdb$relation_fields where rdb$relation_name = 'MON$ATTACHMENTS' and rdb$field_name = 'MON$SYSTEM_FLAG'") != "0";
            using var rows = database.Query($"select mon$user from mon$attachments where mon$attachment_id <> current_connection {(system ? "and mon$system_flag = 0" : "")}");
            while (rows.Read()) others.Add(rows.Text(0) ?? "?");
        }
        return new Identity(database.EngineVersion(), others.Count, others);
    }

    /// <summary>Which of the names can no longer be used without quotes.</summary>
    private static List<string> ReservedNames(WorkerRequest request)
    {
        using var database = new Database(request.Database, request.User, request.Password, "UTF8");
        var reserved = new List<string>();
        foreach (var name in request.Lines)
        {
            try { database.Execute($"select 1 as {name} from rdb$database"); }
            catch (FirebirdException) { reserved.Add(name); }
        }
        return reserved;
    }

    private static List<string[]> Rows(WorkerRequest request)
    {
        using var database = new Database(request.Database, request.User, request.Password);
        var result = new List<string[]>();
        foreach (var query in request.Lines)
        {
            using var rows = database.Query(query);
            for (var row = 0; row < 100 && rows.Read(); row++)
                result.Add(Enumerable.Range(0, rows.Columns.Length).Select(i => rows.Text(i) ?? "NULL").ToArray());
        }
        return result;
    }

    /// <summary>Runs each statement in its own transaction and returns the failures.</summary>
    private static List<string> Execute(WorkerRequest request)
    {
        using var database = new Database(request.Database, request.User, request.Password, "UTF8", writable: true);
        var failures = new List<string>();
        foreach (var sql in request.Lines)
        {
            try
            {
                database.Execute(sql);
                database.Commit();
            }
            catch (FirebirdException error)
            {
                failures.Add($"{sql}: {error.Message}");
                database.Rollback();
            }
        }
        return failures;
    }
}
