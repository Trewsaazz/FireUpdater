namespace FireUpdater;

/// <summary>One of the Firebird engines shipped with the program.</summary>
internal sealed record Engine(string Version)
{
    /// <summary>32-bit, and only their gbak is used: to bring old files into the format that 2.5 reads.</summary>
    public static readonly Engine V15 = new("1.5"), V20 = new("2.0");

    public static readonly Engine V25 = new("2.5"), V30 = new("3.0"), V40 = new("4.0"), V50 = new("5.0");

    public static readonly Engine[] Targets = [V30, V40, V50];

    public string Folder => Path.Combine(AppContext.BaseDirectory, "engines", Version);

    /// <summary>Compares as numbers; every version has one digit on each side.</summary>
    public bool IsAtLeast(Engine other) => string.CompareOrdinal(Version, other.Version) >= 0;

    /// <summary>The engine that reads databases of a version such as "2.0".</summary>
    public static Engine ForSource(string version) => version[0] switch
    {
        '2' => V25,
        '3' => V30,
        '4' or '5' => V50,
        _ => throw new UserException($"Firebird {version} databases are not supported.", "FireUpdater reads Firebird 2.0 to 5.0."),
    };

    public static Engine ForTarget(string version) =>
        Array.Find(Targets, engine => engine.Version == version || engine.Version == version + ".0")
        ?? throw new UserException($"\"{version}\" is not a version FireUpdater can upgrade to.", "Choose 3.0, 4.0 or 5.0.");

    public override string ToString() => $"Firebird {Version}";
}
