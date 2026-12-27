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
        WorkerTask.TryToCreate => TryToCreate(request),
        WorkerTask.Compile => new Compiler(request, progress).Run(),
        WorkerTask.ReservedNames => ReservedNames(request),
        WorkerTask.Rows => Rows(request),
        WorkerTask.Execute => Execute(request),
        WorkerTask.Users => AccountReader.Read(request),
        WorkerTask.ServerUsers => new Accounts(Database.ServerUsers(request.Database, request.User ?? "SYSDBA", request.Password ?? ""), []),
        WorkerTask.RepairNames => new NameRepair(request).Run(),
        WorkerTask.RepairText => new TableTextRepair(request, progress).Run(),
        WorkerTask.RepairColumns => new ColumnRepair(request).Run(),
        WorkerTask.RepairCollations => new CollationRepair(request).Run(),
        WorkerTask.JoinLetters or WorkerTask.SplitLetters => new SplitLetters(request, progress).Run(),
        WorkerTask.BrokenKeys => new KeyCheck(request, progress).Run(),
        WorkerTask.BrokenRules => new RuleCheck(request, progress).Run(),
        _ => throw new ArgumentOutOfRangeException(nameof(request)),
    };

    private static bool TryToCreate(WorkerRequest request)
    {
        Database.TryToCreate(request.Database, request.User ?? "SYSDBA", request.Password ?? "");
        return true;
    }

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

    /// <summary>
    /// Runs each statement in its own transaction and returns the failures. A database in dialect 1 takes no names in quotes
    /// and no BIGINT or DATE, so for as long as this takes it is put in dialect 3. The comparison would notice if it stayed.
    /// </summary>
    private static List<string> Execute(WorkerRequest request)
    {
        Database Open(int? dialect = null) => new(request.Database, request.User, request.Password, "UTF8", writable: true, turnInto: dialect);
        const byte databaseDialect = 62;
        bool isOld;
        using (var before = Open()) isOld = before.Info(databaseDialect) == 1;
        try { return Execute(Open(isOld ? 3 : null), request); }
        finally { if (isOld) Open(1).Dispose(); }
    }

    private static List<string> Execute(Database open, WorkerRequest request)
    {
        using var database = open;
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
