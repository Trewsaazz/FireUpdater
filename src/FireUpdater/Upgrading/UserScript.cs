using System.Security.Cryptography;
using System.Text;

namespace FireUpdater.Upgrading;

/// <summary>
/// Turns the accounts of an old security database into a script for the new server. A script, because accounts live in
/// the server and not in the database: the administrator reads it and runs it there.
/// </summary>
internal static class UserScript
{
    public static async Task<List<DatabaseUser>> Read(string securityDatabase, IProgressView view, CancellationToken cancel)
    {
        using var work = new WorkArea(WorkArea.Temp);
        view.Begin("Read users");
        var header = HeaderPage.Read(securityDatabase);
        await work.Copy(securityDatabase, "security.fdb", header, cancel);
        var users = await WorkerProcess.Run<List<DatabaseUser>>(new WorkerRequest(WorkerTask.Users, Engine.ForSource(header.Version).Version, work.File("security.fdb")), work.Folder, null, cancel);
        if (users.Count == 0) throw new UserException($"{Path.GetFileName(securityDatabase)} has no user accounts.", "Give the server's security database: security2.fdb for 2.x, security3.fdb for 3.0, security4.fdb for 4.0.");
        view.End(Words.Count(users.Count, "account"));
        return users;
    }

    /// <param name="keepPasswords">Copies the stored password hashes instead of inventing new passwords.</param>
    public static string Write(IEnumerable<DatabaseUser> users, bool keepPasswords)
    {
        var script = new StringBuilder();
        script.Append(keepPasswords
            ? """
              -- Accounts with their old passwords, for Firebird 3.0 or later.
              -- Keep this file private and delete it after use: password hashes can be attacked offline.
              --
              -- Stop the Firebird server, then run this in its folder:
              --     isql -user SYSDBA security.db -i <this file>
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
              --     isql -user SYSDBA -password ... <database> -i <this file>

              """);
        script.AppendLine();
        foreach (var user in users)
        {
            if (user.Name == "SYSDBA")
            {
                script.AppendLine("-- SYSDBA is left out: it already exists on the new server, with the password chosen there.").AppendLine();
                continue;
            }
            var name = Sql.Quote(user.Name);
            // The old hash of a 2.x account only works with the old login method.
            var legacy = keepPasswords && user.SrpVerifier is null && user.LegacyHash is not null;
            var plugin = legacy ? "Legacy_UserManager" : "Srp";
            script.Append($"create or alter user {name} password '{Password(legacy ? 8 : 16)}'");
            if (user.First is { Length: > 0 }) script.Append($" firstname {Sql.Text(user.First)}");
            if (user.Middle is { Length: > 0 }) script.Append($" middlename {Sql.Text(user.Middle)}");
            if (user.Last is { Length: > 0 }) script.Append($" lastname {Sql.Text(user.Last)}");
            script.AppendLine($"{(user.Active || legacy ? "" : " inactive")} using plugin {plugin}{(user.Admin ? " grant admin role" : "")};").AppendLine("commit;");
            if (legacy)
                script.AppendLine($"update plg$users set plg$passwd = {Sql.Text(user.LegacyHash!)} where plg$user_name = {Sql.Text(user.Name)};").AppendLine("commit;");
            else if (keepPasswords && user.SrpVerifier is not null)
                script.AppendLine($"update plg$srp set plg$verifier = x'{user.SrpVerifier}', plg$salt = x'{user.SrpSalt}' where plg$user_name = {Sql.Text(user.Name)};").AppendLine("commit;");
            script.AppendLine();
        }
        return script.ToString();
    }

    private static string Password(int length) => RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789", length);
}
