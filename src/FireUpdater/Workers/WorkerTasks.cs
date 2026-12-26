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
        WorkerTask.Users => Users(request),
        WorkerTask.RepairNames => new NameRepair(request).Run(),
        WorkerTask.RepairText => new TableTextRepair(request, progress).Run(),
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

    /// <summary>The accounts in a security database, with what is needed to keep their passwords.</summary>
    private static List<DatabaseUser> Users(WorkerRequest request)
    {
        using var database = new Database(request.Database, request.User, request.Password);
        bool Has(string table) => database.Scalar($"select count(*) from rdb$relations where rdb$relation_name = {Sql.Text(table)}") != "0";
        var users = new Dictionary<string, DatabaseUser>(StringComparer.Ordinal);

        void Read(string table, string columns, Func<Database.Statement, DatabaseUser, DatabaseUser> add)
        {
            using var rows = database.Query($"select {columns} from {table}");
            while (rows.Read())
            {
                var name = rows.Text(0) ?? "";
                var user = users.GetValueOrDefault(name) ?? new DatabaseUser(name, rows.Text(1), rows.Text(2), rows.Text(3), false, null, null, null, true);
                users[name] = add(rows, user);
            }
        }

        if (Has("RDB$USERS"))
            Read("rdb$users", "rdb$user_name, rdb$first_name, rdb$middle_name, rdb$last_name, rdb$passwd", (rows, user) => user with { LegacyHash = rows.Text(4) });
        if (Has("PLG$USERS"))
            Read("plg$users", "plg$user_name, plg$first_name, plg$middle_name, plg$last_name, plg$passwd", (rows, user) => user with { LegacyHash = rows.Text(4) });
        if (Has("PLG$SRP"))
            Read("plg$srp", "plg$user_name, plg$first, plg$middle, plg$last, plg$verifier, plg$salt, plg$active", (rows, user) => user with
            {
                SrpVerifier = Convert.ToHexString(rows.Bytes(4)), SrpSalt = Convert.ToHexString(rows.Bytes(5)), Active = rows.IsNull(6) || rows.Text(6) == "true",
            });
        using (var admins = database.Query("select distinct rdb$user from rdb$user_privileges where rdb$relation_name = 'RDB$ADMIN' and rdb$user_type = 8"))
            while (admins.Read())
                if (users.TryGetValue(admins.Text(0)!, out var admin)) users[admin.Name] = admin with { Admin = true };
        return users.Values.OrderBy(user => user.Name, StringComparer.Ordinal).ToList();
    }
}
