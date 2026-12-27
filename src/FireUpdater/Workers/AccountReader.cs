using FireUpdater.Firebird;

namespace FireUpdater.Workers;

/// <summary>Reads the accounts of a server, from its security database or through any database of a running 3.0 or later.</summary>
internal static class AccountReader
{
    public static Accounts Read(WorkerRequest request)
    {
        using var database = new Database(request.Database, request.User, request.Password);
        bool Has(string table, string? column = null) => database.Scalar($"select count(*) from rdb$relation_fields where rdb$relation_name = {Sql.Text(table)}{(column is null ? "" : $" and rdb$field_name = {Sql.Text(column)}")}") != "0";
        var users = new Dictionary<string, DatabaseUser>(StringComparer.Ordinal);

        void Read(string table, string columns, Func<Database.Statement, DatabaseUser, DatabaseUser> add)
        {
            using var rows = database.Query($"select {columns} from {table}");
            while (rows.Read())
            {
                var name = rows.Text(0) ?? "";
                // The same name can have an account for each login method.
                var user = users.GetValueOrDefault(name) ?? new DatabaseUser(name, null, null, null, false, null, null, null, true);
                users[name] = add(rows, user with { First = Either(user.First, 1), Middle = Either(user.Middle, 2), Last = Either(user.Last, 3) });

                string? Either(string? known, int column) => string.IsNullOrEmpty(known) ? rows.Text(column) : known;
            }
        }

        var isServer = request.User is not null;
        if (isServer)
        {
            Read("sec$users", "sec$user_name, sec$first_name, sec$middle_name, sec$last_name, sec$active, sec$admin, sec$description", (rows, user) =>
                user with { Active = user.Active && (rows.IsNull(4) || rows.Text(4) == "true"), Admin = user.Admin || rows.Text(5) == "true", Comment = user.Comment ?? Blob(rows, 6) });
            using var attributes = database.Query("select sec$user_name, sec$key, sec$value from sec$user_attributes");
            while (attributes.Read())
                if (users.TryGetValue(attributes.Text(0)!, out var user)) user.Attributes[attributes.Text(1)!] = attributes.Text(2) ?? "";
        }
        else
        {
            if (Has("RDB$USERS"))
                Read("rdb$users", "rdb$user_name, rdb$first_name, rdb$middle_name, rdb$last_name, rdb$passwd", (rows, user) => user with { LegacyHash = rows.Text(4) });
            if (Has("PLG$USERS"))
                Read("plg$users", "plg$user_name, plg$first_name, plg$middle_name, plg$last_name, plg$passwd, plg$comment", (rows, user) => user with { LegacyHash = rows.Text(4), Comment = Blob(rows, 5) });
            if (Has("PLG$SRP"))
                Read("plg$srp", "plg$user_name, plg$first, plg$middle, plg$last, plg$verifier, plg$salt, plg$active, plg$comment, plg$attributes", (rows, user) => user with
                {
                    SrpVerifier = Convert.ToHexString(rows.Bytes(4)), SrpSalt = Convert.ToHexString(rows.Bytes(5)), Active = rows.IsNull(6) || rows.Text(6) == "true",
                    Comment = Blob(rows, 7) ?? user.Comment,
                    Attributes = (Blob(rows, 8) ?? "").Split('\n').Select(line => line.Split('=', 2)).Where(pair => pair.Length == 2).ToDictionary(pair => pair[0], pair => pair[1]),
                });
            using var admins = database.Query("select distinct rdb$user from rdb$user_privileges where rdb$relation_name = 'RDB$ADMIN' and rdb$user_type = 8");
            while (admins.Read())
                if (users.TryGetValue(admins.Text(0)!, out var admin)) users[admin.Name] = admin with { Admin = true };
        }

        string? Blob(Database.Statement rows, int column) => rows.IsNull(column) ? null : TextRepair.Lenient(database.ReadBlob(rows.BlobId(column)));

        var others = new List<string>();
        var (creators, mappings, prefix) = isServer ? ("SEC$DB_CREATORS", "SEC$GLOBAL_AUTH_MAPPING", "sec$") : ("RDB$DB_CREATORS", "RDB$AUTH_MAPPING", "rdb$");
        if (Has(creators))
        {
            using var rows = database.Query($"select {prefix}user, {prefix}user_type from {creators}");
            while (rows.Read())
            {
                var name = Sql.Quote(rows.Text(0)!);
                // Such a role belongs to the security database, which a script in another database cannot change.
                others.Add(rows.Number(1) != 13 ? $"grant create database to user {name}" : name == "\"RDB$ADMIN\"" ? $"grant create database to role {name}"
                    : $"-- Create the role {name} in the new server's security database, and there: grant create database to role {name}");
            }
        }
        if (Has(mappings))
        {
            using var rows = database.Query($"select {string.Join(", ", new[] { "name", "using", "plugin", "db", "from_type", "from", "to_type", "to" }.Select(column => $"{prefix}map_{column}"))} from {mappings}");
            while (rows.Read())
            {
                var plugin = rows.Text(1) switch
                {
                    "P" when rows.Text(2) is { Length: > 0 } name => $"plugin {Sql.Quote(name)}",
                    "P" => "any plugin",
                    "S" => "any plugin serverwide",
                    "M" => "mapping",
                    _ => "*",
                };
                var place = rows.Text(3) is { Length: > 0 } file ? $" in {Sql.Quote(file)}" : "";
                var from = rows.Text(5) is null or "*" ? $"any {Sql.Quote(rows.Text(4)!)}" : $"{Sql.Quote(rows.Text(4)!)} {Sql.Quote(rows.Text(5)!)}";
                others.Add($"create or alter global mapping {Sql.Quote(rows.Text(0)!)} using {plugin}{place} from {from} to {(rows.Number(6) == 1 ? "role" : "user")}{(rows.Text(7) is { Length: > 0 } to ? " " + Sql.Quote(to) : "")}");
            }
        }
        return new Accounts(users.Values.OrderBy(user => user.Name, StringComparer.Ordinal).ToList(), others);
    }
}
