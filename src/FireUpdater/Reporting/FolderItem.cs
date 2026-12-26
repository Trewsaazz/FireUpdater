namespace FireUpdater.Reporting;

/// <summary>One database of a folder, and how it went.</summary>
internal sealed class FolderItem(string name, UpgradeOptions options)
{
    public string Name => name;
    public UpgradeOptions Options { get; set; } = options;
    public string Version { get; set; } = "";

    /// <summary>Roughly how long an upgrade takes, once it was checked.</summary>
    public TimeSpan Estimate { get; set; }

    /// <summary>Empty until it is finished.</summary>
    public string Outcome { get; set; } = "";
    public int Code { get; set; }
    public string? Report { get; set; }

    /// <summary>What a person has to do before it can be upgraded.</summary>
    public List<string> ToDo { get; } = [];
}
