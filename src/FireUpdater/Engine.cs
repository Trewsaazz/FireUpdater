using System.Diagnostics;
using System.Text.RegularExpressions;

namespace FireUpdater;

/// <summary>One of the Firebird engines shipped with the program.</summary>
internal sealed partial record Engine(string Version)
{
    /// <summary>32-bit, and only their gbak is used: to bring old files into the format that 2.5 reads.</summary>
    public static readonly Engine V15 = new("1.5"), V20 = new("2.0");

    public static readonly Engine V25 = new("2.5"), V30 = new("3.0"), V40 = new("4.0"), V50 = new("5.0");

    public static readonly Engine[] Targets = [V30, V40, V50];

    /// <summary>
    /// Looks whether everything is there each time. Windows would take a missing file from another Firebird on this computer,
    /// or end the program without a word, and then the database would get the blame.
    /// </summary>
    public string Folder
    {
        get
        {
            var engines = Path.Combine(AppContext.BaseDirectory, "engines");
            foreach (var (name, size) in Files.Value.Where(file => file.Name.StartsWith(Version + '\\', StringComparison.Ordinal)))
                if (new FileInfo(Path.Combine(engines, name)) is var file && (!file.Exists || file.Length != size && file.Extension != ".conf"))
                    throw new UserException($"FireUpdater is not complete: {file.FullName} is {(file.Exists ? "not whole" : "missing")}.",
                        "Unpack the whole zip file into a folder of its own, and start the program there. If the file is gone again after that, a virus scanner takes it away: tell the scanner to allow that folder.");
            return Path.Combine(engines, Version);
        }
    }

    /// <summary>What the build put there.</summary>
    private static readonly Lazy<List<(string Name, long Size)>> Files = new(() =>
    {
        using var list = new StreamReader(typeof(Engine).Assembly.GetManifestResourceStream("engine-files")!);
        return list.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('|')).Select(line => (line[0], long.Parse(line[1]))).ToList();
    });

    /// <summary>Compares as numbers; every version has one digit on each side.</summary>
    public bool IsAtLeast(Engine other) => string.CompareOrdinal(Version, other.Version) >= 0;

    /// <summary>The engine that reads databases of a version such as "2.0".</summary>
    public static Engine ForSource(string version) => version[0] switch
    {
        // Only on a server: what becomes of a file is read, after 2.0 restored it.
        '1' => throw new UserException($"FireUpdater cannot read a Firebird {version} database through its server.", "Copy the database file from the server, or make a backup of it with the server's gbak, and give that to FireUpdater."),
        '2' => V25,
        '3' => V30,
        // A server of 5.0 also uses files of 4.0, and what it put in them can be too new for 4.0.
        '4' or '5' => V50,
        _ => throw new UserException($"Firebird {version} databases are not supported.", "FireUpdater reads Firebird 1.5 to 5.0. Look for a newer FireUpdater when the database is newer."),
    };

    /// <summary>The "3.0" in what a server says of itself, such as "WI-V3.0.14.33856 Firebird 3.0".</summary>
    public static string VersionIn(string serverVersion) => VersionNumber().Match(serverVersion) is { Success: true } match ? match.Groups[1].Value
        : throw new UserException($"The server's version is not recognised: {serverVersion}", "Copy the database file from the server, and give that to FireUpdater.");

    [GeneratedRegex(@"V(\d\.\d)")]
    private static partial Regex VersionNumber();

    /// <summary>The exact release that is shipped, such as "5.0.5".</summary>
    public string Release
    {
        get
        {
            var file = FileVersionInfo.GetVersionInfo(Path.Combine(Folder, "fbclient.dll"));
            return $"{file.FileMajorPart}.{file.FileMinorPart}.{file.FileBuildPart}";
        }
    }

    public static Engine ForTarget(string version)
    {
        if (Array.Find(Targets, engine => engine.Version == version || engine.Version == version + ".0") is { } target) return target;
        if (Array.Find(Targets, engine => version.StartsWith(engine.Version + ".", StringComparison.Ordinal)) is { } other)
            return other.Release == version ? other : throw new UserException($"FireUpdater brings Firebird {other.Release}, not {version}.", $"Use --to {other.Version}. The database is the same for every {other.Version}.x server.");
        throw new UserException($"\"{version}\" is not a version FireUpdater can upgrade to.", "Choose 3.0, 4.0 or 5.0.");
    }

    public override string ToString() => $"Firebird {Version}";
}
