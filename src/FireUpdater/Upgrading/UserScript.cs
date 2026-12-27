using System.Security.Cryptography;
using System.Text;

namespace FireUpdater.Upgrading;

/// <summary>
/// Turns the accounts of an old security database into a script for the new server. A script, because accounts live in
/// the server and not in the database: the administrator reads it and runs it there.
/// </summary>
internal static class UserScript
{
    /// <param name="source">A copy of a security database, or any database on a running server.</param>
    public static async Task<Accounts> Read(Location source, string? user, string? password, IProgressView view, CancellationToken cancel)
    {
        using var work = new WorkArea(WorkArea.Temp);
        view.Begin("Read users");
        Accounts accounts;
        if (source.IsServer)
        {
            var request = new WorkerRequest(WorkerTask.ServerVersion, Engine.V50.Version, source.Host!, user, password);
            var version = await WorkerProcess.Run<string>(request, work.Folder, null, cancel);
            // From 3.0 on the accounts are in tables that every database shows.
            accounts = await WorkerProcess.Run<Accounts>(Engine.VersionIn(version)[0] is '1' or '2' ? request with { Task = WorkerTask.ServerUsers } : request with { Task = WorkerTask.Users, Database = source.Connection }, work.Folder, null, cancel);
        }
        else
        {
            var header = HeaderPage.Read(source.Path);
            if (header.OdsMajor == 10) throw new UserException($"The accounts of Firebird {header.Version} cannot be read from its file.", "Start the old server, and give any database on it: fireupdater users localhost:PATH.");
            await work.Copy(source.Path, "security.fdb", header, cancel);
            accounts = await WorkerProcess.Run<Accounts>(new WorkerRequest(WorkerTask.Users, Engine.ForSource(header.Version).Version, work.File("security.fdb")), work.Folder, null, cancel);
            if (accounts.Users.Count == 0) throw new UserException($"{source.DisplayName} has no user accounts.", "Give the server's security database: security2.fdb for 2.x, security3.fdb for 3.0, security4.fdb for 4.0.");
        }
        view.End(Words.Count(accounts.Users.Count, "account"));
        return accounts;
    }

    /// <param name="keepPasswords">Copies the stored password hashes instead of inventing new passwords.</param>
    public static string Write(Accounts accounts, bool keepPasswords)
    {
        var script = new StringBuilder();
        script.Append(keepPasswords
            ? """
              -- Accounts with their old passwords, for Firebird 3.0 or later.
              -- Keep this file private and delete it after use: password hashes can be attacked offline.
              --
              -- Stop the Firebird server, then run this in its folder:
              --     isql -user SYSDBA -ch UTF8 security.db -i <this file>
              -- Accounts from Firebird 2.x keep the old login method. For those, firebird.conf needs:
              --     AuthServer = Srp256, Srp, Legacy_Auth
              --     UserManager = Srp, Legacy_UserManager
              --     WireCrypt = Enabled
              -- That method is weak. Give these users a new password with the Srp plugin when you can.

              """
            : """
              -- Accounts with new passwords, for Firebird 3.0 or later.
              -- Keep this file private, tell each user their password, then delete it.
              --
              -- Run it on the new server as SYSDBA, connected to any database:
              --     isql -user SYSDBA -password ... -ch UTF8 <database> -i <this file>

              """);
        script.AppendLine();
        foreach (var user in accounts.Users)
        {
            if (user.Name == "SYSDBA")
            {
                script.AppendLine("-- SYSDBA is left out: it already exists on the new server, with the password chosen there.").AppendLine();
                continue;
            }
            // The old hash of a 2.x account only works with the old login method, and some have an account for both.
            var hasLegacy = keepPasswords && user.LegacyHash is not null;
            if (!hasLegacy || user.SrpVerifier is not null) Add(user, legacy: false);
            if (hasLegacy) Add(user, legacy: true);
        }
        if (accounts.Others.Count > 0)
        {
            script.AppendLine("-- Who may create databases, and which logins count as another user or role.");
            foreach (var statement in accounts.Others) script.AppendLine(statement + ";");
            script.AppendLine("commit;");
        }
        return script.ToString();

        void Add(DatabaseUser user, bool legacy)
        {
            var name = Sql.Quote(user.Name);
            var plugin = legacy ? "Legacy_UserManager" : "Srp";
            script.Append($"create or alter user {name} password '{Password(legacy ? 8 : 16)}'");
            if (user.First is { Length: > 0 }) script.Append($" firstname {Sql.Text(user.First)}");
            if (user.Middle is { Length: > 0 }) script.Append($" middlename {Sql.Text(user.Middle)}");
            if (user.Last is { Length: > 0 }) script.Append($" lastname {Sql.Text(user.Last)}");
            script.AppendLine($"{(user.Active || legacy ? "" : " inactive")} using plugin {plugin}{(user.Admin ? " grant admin role" : "")}{(legacy ? "" : Tags(user))};").AppendLine("commit;");
            if (user.Comment is { Length: > 0 }) script.AppendLine($"comment on user {name} using plugin {plugin} is {Sql.Text(user.Comment)};").AppendLine("commit;");
            if (legacy)
                script.AppendLine($"update plg$users set plg$passwd = {Sql.Text(user.LegacyHash!)} where plg$user_name = {Sql.Text(user.Name)};").AppendLine("commit;");
            else if (keepPasswords && user.SrpVerifier is not null)
                script.AppendLine($"update plg$srp set plg$verifier = x'{user.SrpVerifier}', plg$salt = x'{user.SrpSalt}' where plg$user_name = {Sql.Text(user.Name)};").AppendLine("commit;");
            script.AppendLine();
        }
    }

    private static string Tags(DatabaseUser user) =>
        user.Attributes.Count == 0 ? "" : $" tags ({string.Join(", ", user.Attributes.Select(pair => $"{Sql.Quote(pair.Key)} = {Sql.Text(pair.Value)}"))})";

    private static string Password(int length) => RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789", length);
}
