using System.Text;
using System.Text.RegularExpressions;

namespace FireUpdater.Upgrading;

/// <summary>Brings the aliases and settings of an old server to a new one, as text to paste into its files.</summary>
internal static partial class ServerSettings
{
    /// <summary>Settings that newer versions no longer have, from comparing the firebird.conf of the official kits, and the version they are gone in.</summary>
    private static readonly Dictionary<string, string> Gone = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Authentication"] = "3.0", ["CompleteBooleanEvaluation"] = "3.0", ["LegacyHash"] = "3.0", ["LockGrantOrder"] = "3.0", ["LockSemCount"] = "3.0", ["LockSignal"] = "3.0",
        ["OldColumnNaming"] = "3.0", ["OldParameterOrdering"] = "3.0", ["OldSetClauseSemantics"] = "3.0", ["PriorityBoost"] = "3.0", ["PrioritySwitchDelay"] = "3.0", ["RootDirectory"] = "3.0",
        ["SortMemBlockSize"] = "3.0", ["SortMemUpperLimit"] = "3.0", ["UsePriorityScheduler"] = "3.0",
        ["ClearGTTAtRetaining"] = "5.0", ["LegacyDatabaseFileId"] = "5.0", ["RemotePipeName"] = "5.0", ["TcpLoopbackFastPath"] = "5.0", ["UseLegacyKernelObjectsNames"] = "5.0",
    };

    private static readonly Dictionary<string, string> Remarks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Authentication"] = "For Windows logins, add Win_Sspi to AuthServer instead.",
        ["DefaultDbCachePages"] = "One cache now serves all connections of a database, unless ServerMode is Classic. Was this set for each connection, it can be far higher.",
        ["SecurityDatabase"] = "It names the file with the accounts of the old server. Move them with: fireupdater users",
        ["UdfAccess"] = "Firebird 4.0 and later need this only for libraries of other vendors.",
        ["ExternalFileAccess"] = "The folder has to exist on the new server.", ["DatabaseAccess"] = "The folder has to exist on the new server.", ["TempDirectories"] = "The folder has to exist on the new server.",
    };

    /// <param name="folder">Where the old Firebird is installed, or a copy of its .conf files.</param>
    public static string Write(string folder, Engine target)
    {
        string? Find(params string[] names) => names.Select(name => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
        var (aliases, settings) = (Find("databases.conf", "aliases.conf"), Find("firebird.conf"));
        if (aliases is null && settings is null) throw new UserException($"There is no aliases.conf, databases.conf or firebird.conf in {folder}.", "Give the folder in which the old Firebird is installed, for example \"C:\\Program Files\\Firebird\\Firebird_2_5\".");

        var text = new StringBuilder();
        text.AppendLine("# For databases.conf on the new server.");
        if (aliases is not null)
            // Without what comes with every Firebird.
            foreach (var entry in Entries(aliases).Where(entry => !entry[0].Contains("$(dir_", StringComparison.Ordinal)))
            {
                var alias = Setting().Match(entry[0]);
                var upgraded = alias.Success ? Path.ChangeExtension(alias.Groups[2].Value, null) + $".fb{target.Version.Replace(".", "")}.fdb" : "";
                text.AppendLine(File.Exists(upgraded) ? $"{alias.Groups[1].Value} = {upgraded}" : entry[0]);
                foreach (var line in entry.Skip(1)) text.AppendLine(line);
            }
        text.AppendLine("# Each has to name the upgraded file, as the new server sees it.").AppendLine();

        text.AppendLine("# For firebird.conf on the new server: what was changed on the old one.");
        foreach (var match in settings is null ? [] : Entries(settings).Select(entry => Setting().Match(entry[0])).Where(match => match.Success))
        {
            var (name, value) = (match.Groups[1].Value, match.Groups[2].Value);
            var isGone = Gone.TryGetValue(name, out var version) && string.CompareOrdinal(target.Version, version) >= 0;
            if (Remarks.TryGetValue(name, out var remark)) text.AppendLine($"# {remark}");
            text.AppendLine(isGone ? $"# {name} = {value}   (Firebird {version} no longer has this)" : name.Equals("SecurityDatabase", StringComparison.OrdinalIgnoreCase) ? $"# {name} = {value}" : $"{name} = {value}");
        }
        // The new server would open no database at all with the plug-in of the old one, which it does not have.
        return EnginePlugin().Replace(text.ToString(), target.IsAtLeast(Engine.V40) ? "Engine13" : "Engine12");
    }

    [GeneratedRegex(@"(?<=^\s*Providers\s*=.*)\bEngine1\d\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex EnginePlugin();

    /// <summary>Every line that is no comment, with the block in braces that can follow it.</summary>
    private static List<List<string>> Entries(string file)
    {
        var entries = new List<List<string>>();
        var isInside = false;
        foreach (var line in TextRepair.Lenient(File.ReadAllBytes(file)).TrimStart('\uFEFF').Split('\n').Select(line => line.TrimEnd()).Where(line => line.Trim() is not "" && line.Trim()[0] != '#'))
        {
            isInside |= line.Trim()[0] == '{';
            if (isInside && entries.Count > 0) entries[^1].Add(line);
            else entries.Add([line.Trim()]);
            if (line.Contains('}')) isInside = false;
        }
        return entries;
    }

    [GeneratedRegex(@"^([^=]+?)\s*=\s*(.*?)$")]
    private static partial Regex Setting();
}
