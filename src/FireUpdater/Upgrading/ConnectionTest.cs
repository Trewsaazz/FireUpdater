using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace FireUpdater.Upgrading;

/// <summary>Signs in at a server the way programs do, new ones and old ones, and explains what is in the way.</summary>
internal static partial class ConnectionTest
{
    /// <param name="Version">Of the server, when somebody could sign in.</param>
    /// <param name="OldPrograms">Whether a program with the client library of 2.5 can sign in too.</param>
    /// <param name="Obstacles">What was in the way, and what to do about it.</param>
    public sealed record Outcome(string? Version, bool SignsIn, bool OldPrograms, List<Obstacle> Obstacles);

    public sealed record Obstacle(string Title, string Advice);

    private const int DefaultPort = 3050;

    public static async Task<Outcome> Run(Location database, string user, string password, IProgressView view, CancellationToken cancel)
    {
        view.Begin("Reach");
        var (host, port) = HostAndPort().Match(database.Host!) is { Success: true } match && int.TryParse(match.Groups[2].Value, out var number) ? (match.Groups[1].Value, number) : (database.Host!, DefaultPort);
        host = host.Trim('[', ']');
        if (await Reach(host, port, cancel) is { } refused)
        {
            view.End("no answer");
            return new Outcome(null, false, false, [new Obstacle($"Nothing answers on port {port} of {host}: {refused}",
                "Check the name, that the Firebird service runs, its RemoteServicePort in firebird.conf, and that the firewall of the server lets this port through. Add the port when it is not 3050: SERVER/PORT:PATH.")]);
        }
        view.End($"{host} answers on port {port}");

        using var work = new WorkArea(WorkArea.Temp);
        var obstacles = new List<Obstacle>();
        string? version = null;
        async Task<bool> SignIn(Engine client, bool isOld)
        {
            try
            {
                var identity = await WorkerProcess.Run<Identity>(new WorkerRequest(WorkerTask.Identify, client.Version, database.Connection, user, password), work.Folder, null, cancel);
                version ??= identity.EngineVersion;
                return true;
            }
            catch (FirebirdException error)
            {
                obstacles.Add(Explain(error, user, isOld));
                return false;
            }
        }

        view.Begin("Sign in");
        var signsIn = await SignIn(Engine.V50, isOld: false);
        view.End(signsIn ? $"{version}, as {user}" : "refused");
        view.Begin("Old programs");
        // When a new client cannot sign in for a reason that counts for both, saying it twice does not help.
        var old = await SignIn(Engine.V25, isOld: true);
        if (!signsIn && !old) obstacles.RemoveAt(1);
        view.End(old ? "can sign in with the client library of 2.5" : "cannot sign in with the client library of 2.5");
        return new Outcome(version, signsIn, old, obstacles);
    }

    private static async Task<string?> Reach(string host, int port, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, limit.Token);
            return null;
        }
        catch (SocketException error) { return error.Message; }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return "it does not answer within ten seconds."; }
    }

    private const string AllowOld = """
        Best is to give the program the fbclient.dll of the new version, of 32 or 64 bits as the program is. Otherwise allow the old way on the server, which is weaker. In firebird.conf, and restart it:
            AuthServer = Srp256, Srp, Legacy_Auth
            UserManager = Srp, Legacy_UserManager
            WireCrypt = Enabled
        """;

    /// <summary>The numbers are those of Firebird's iberror.h.</summary>
    private static Obstacle Explain(FirebirdException error, string user, bool isOld) => error.Code switch
    {
        335544472 when isOld => new($"Programs with an old client library cannot sign in as {user}", $"{AllowOld}\nThen give the account a password for the old way: create user {user} password '...' using plugin Legacy_UserManager;"),
        335544472 => new("The name or the password is wrong, or the server does not know this account", "Accounts are not in a database. Move them from the old server with: fireupdater users. An account that was moved with its old password needs Legacy_Auth in AuthServer, in the server's firebird.conf."),
        FirebirdException.LoginMethods when !isOld => new("The server allows no way to sign in that this program knows", FirebirdException.LoginMethodsAdvice),
        FirebirdException.NoUsers => new("Nobody can sign in at this server yet", FirebirdException.NoUsersAdvice),
        335545064 or 335545065 or 335545066 or 335544421 or 335544726 when isOld => new("Programs with an old client library are turned away, because they cannot encrypt the connection", AllowOld),
        335545064 or 335545065 or 335545066 => new("The server and this computer do not agree on encrypting the connection", "Set WireCrypt = Enabled in the server's firebird.conf, and restart it."),
        335544344 => new("The server cannot open this database", $"The path is as the server sees it, and an alias has to be in its databases.conf. The account of the Firebird service needs permission to read and write the file. The server says: {error.Message.ReplaceLineEndings(" ")}"),
        335544831 => new("The server only opens databases in certain folders", "Move the file there, or add its folder to DatabaseAccess in the server's firebird.conf, and restart it."),
        335544379 => new("The file belongs to another version of Firebird than the server", "Upgrade it to the version of the server with: fireupdater upgrade."),
        335544528 => new("The database is closed for maintenance", "Open it on the server with: gfix -online."),
        _ => new(isOld ? "Programs with an old client library cannot sign in" : "The server does not let this program in", error.Message.ReplaceLineEndings(" ")),
    };

    [GeneratedRegex(@"^(.+)/(\w+)$")]
    private static partial Regex HostAndPort();
}
