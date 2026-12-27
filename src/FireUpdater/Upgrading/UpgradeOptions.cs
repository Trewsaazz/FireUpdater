namespace FireUpdater.Upgrading;

internal sealed record UpgradeOptions(Location Source, Engine Target)
{
    /// <summary>Where the result goes; next to the source when not given.</summary>
    public Location? Output { get; init; }

    public string? User { get; init; }
    public string? Password { get; init; }
    public string? TargetUser { get; init; }
    public string? TargetPassword { get; init; }

    /// <summary>The character set old names and code were typed in.</summary>
    public string? NameCharset { get; init; }

    /// <summary>The same for the data in UNICODE_FSS columns.</summary>
    public string? DataCharset { get; init; }

    /// <summary>Goes on without columns whose formula needs a library that is not here: they are NULL in the result.</summary>
    public bool EmptyLibraryColumns { get; init; }

    /// <summary>Where the temporary files go; next to the result when not given.</summary>
    public string? WorkFolder { get; init; }
}

/// <summary>What happened, for the screen and the report.</summary>
internal sealed class UpgradeResult
{
    public required Location Source { get; init; }
    public required string Target { get; init; }
    public DateTime Started { get; init; } = DateTime.Now;
    public TimeSpan Duration { get; set; }

    /// <summary>Roughly how long the rest takes on this computer, known after the check.</summary>
    public TimeSpan Estimate { get; set; }
    public string SourceVersion { get; set; } = "";
    public string SourceDescription { get; set; } = "";
    public List<Problem> Problems { get; set; } = [];
    public List<string> Repairs { get; init; } = [];
    public List<Difference> Differences { get; set; } = [];
    public Location? Output { get; set; }

    /// <summary>Every name in the database, for taking them out of a support file. Not in any report.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>True only when the comparison ran and everything matched.</summary>
    public bool Verified { get; set; }

    public int Tables { get; set; }
    public long Rows { get; set; }
    public List<TableRows> TableRows { get; set; } = [];

    public bool IsBlocked => Problems.Any(problem => problem.Kind is ProblemKind.Blocks or ProblemKind.NeedsAnswer);

    /// <summary><see cref="UpgradeOptions.EmptyLibraryColumns"/> would settle all that is in the way.</summary>
    public bool NeedsOnlyEmptyColumns => IsBlocked && Problems.All(problem => problem.CanEmptyColumns || problem.Kind is not (ProblemKind.Blocks or ProblemKind.NeedsAnswer));
}

internal sealed record TableRows(string Name, long Rows, bool Identical);

/// <summary>Where the program reports what it is doing.</summary>
internal interface IProgressView
{
    void Begin(string step);
    /// <param name="done">The part of the step that is done, from 0 to 1, or 0 when nobody can tell.</param>
    void Detail(string text, double done = 0);
    void End(string summary);
}
