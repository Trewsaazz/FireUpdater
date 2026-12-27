using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace FireUpdater.Tests;

/// <summary>A real Firebird server from the official kit, reachable only from this machine, on a port of its own.</summary>
internal sealed class PrivateServer : IDisposable
{
    /// <summary>The 2.x kits come with this login.</summary>
    public const string Password = "masterkey";

    private readonly Process _process;
    private readonly string _folder = Directory.CreateTempSubdirectory("fireupdater-server-").FullName;

    /// <param name="kit">Start of the kit's file name in third_party/download.</param>
    /// <param name="users">SQL to run in the security database before the server starts.</param>
    /// <param name="access">How programs may sign in, for a server of 3.0 or later. By default old ones can too.</param>
    public PrivateServer(string kit, string users = "", string access = "AuthServer = Srp256, Srp, Legacy_Auth\nUserManager = Srp, Legacy_UserManager\nWireCrypt = Enabled\n")
    {
        var archive = Directory.EnumerateFiles(Path.Combine(Root(), "third_party", "download"), kit + "*.zip").Where(file => !file.Contains("embed", StringComparison.Ordinal)).Order().LastOrDefault();
        if (archive is null) Assert.Skip($"The kit {kit} is not in third_party/download; eng/make-fixtures.ps1 fetches the 2.0 one.");
        ZipFile.ExtractToDirectory(archive, _folder);

        var port = FreePort();
        Host = $"127.0.0.1/{port}"; // "localhost" tries IPv6 first, and Windows needs two seconds to say that nobody is there
        var isOld = File.Exists(Path.Combine(_folder, "bin", "fbserver.exe"));
        // Port and names of its own: this machine may already run a Firebird server.
        File.WriteAllText(Path.Combine(_folder, "firebird.conf"), $"RemoteServicePort = {port}\nRemoteBindAddress = 127.0.0.1\nIpcName = FU{port}\nRemotePipeName = fu{port}\n"
            + (isOld ? "" : access));
        if (!isOld)
        {
            File.WriteAllText(Path.Combine(_folder, "init.sql"), $"create user SYSDBA password '{Password}' using plugin Srp;\ncommit;\n{users}");
            RunHere("isql.exe", "-q", "-bail", "-ch", "UTF8", "-user", "SYSDBA", "-i", "init.sql", "security.db");
        }
        // Since 3.0 a port on the command line makes the server forget RemoteBindAddress, and listen to the whole network.
        _process = Process.Start(Info(isOld ? "bin/fbserver.exe" : "firebird.exe", isOld ? ["-a", "-p", port.ToString()] : ["-a"]))!;
        WaitForPort(port);
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(listener => listener.Port == port && !IPAddress.IsLoopback(listener.Address)))
        {
            Dispose();
            Assert.Fail("The server, whose password everyone knows, can be reached from the network.");
        }
    }

    public string Host { get; }

    public string Folder => _folder;

    /// <summary>The path of a database on this server, in a folder that is removed with it.</summary>
    public string PathOf(string name) => Path.Combine(_folder, name);

    public void RunHere(string program, params string[] arguments)
    {
        var info = Info(program, arguments);
        info.RedirectStandardError = true;
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{program} ended with {process.ExitCode}: {errors}");
    }

    private ProcessStartInfo Info(string program, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(_folder, program), arguments) { WorkingDirectory = _folder, CreateNoWindow = true };
        info.Environment["FIREBIRD"] = _folder;
        return info;
    }

    public static string Root()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "FireUpdater.slnx"))) folder = Path.GetDirectoryName(folder)!;
        return folder;
    }

    /// <summary>Below the ports that Windows gives to connections: one of those could take it before the server starts.</summary>
    private static int _nextPort = Random.Shared.Next(20000, 45000);

    private static int FreePort()
    {
        while (true)
        {
            var port = Interlocked.Increment(ref _nextPort);
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                listener.Start();
                return port;
            }
            catch (SocketException) { } // in use
        }
    }

    private void WaitForPort(int port)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            Assert.False(_process.HasExited, "The server ended at once.");
            try { using var client = new TcpClient("127.0.0.1", port); return; }
            catch (SocketException) { Thread.Sleep(100); }
        }
        Assert.Fail("The server did not start.");
    }

    /// <summary>As a crash or a power cut there.</summary>
    public void Stop() => _process.Kill(entireProcessTree: true);

    public void Dispose()
    {
        // Only shown when the test fails.
        var log = Path.Combine(_folder, "firebird.log");
        TestContext.Current.TestOutputHelper?.WriteLine($"{Host} {(_process?.HasExited == true ? $"had ended with {_process.ExitCode}" : "was running")}. {(File.Exists(log) ? File.ReadAllText(log) : "")}");
        _process?.Kill(entireProcessTree: true);
        _process?.WaitForExit();
        _process?.Dispose();
        try { Directory.Delete(_folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // Windows cleans the temp folder
    }
}
