namespace FireUpdater.Upgrading;

/// <summary>
/// The functions of ib_udf and fbudf, the libraries every old Firebird came with. Firebird 4.0 dropped them and ships a
/// script that puts built-in versions in their place. Those return NULL for NULL, where the libraries returned 0 or empty text.
/// </summary>
internal static class LegacyFunctions
{
    private const string ScriptCondition = "RDB$MODULE_NAME is not null";

    public static bool IsStandard(ExternalFunction function) =>
        Path.GetFileNameWithoutExtension(function.Module.Replace('/', '\\')).ToLowerInvariant() is "ib_udf" or "fbudf";

    /// <summary>
    /// Firebird's script goes by function name alone, so it would also replace another vendor's function that has the
    /// same name. This version only touches functions from the standard libraries.
    /// </summary>
    public static string Script(Engine target, IEnumerable<ExternalFunction> standard)
    {
        var script = File.ReadAllText(Path.Combine(target.Folder, "misc", "upgrade", "v4.0", "udf_replace.sql"));
        if (!script.Contains(ScriptCondition, StringComparison.Ordinal)) throw new InvalidOperationException("udf_replace.sql changed; its conditions are not where they were.");
        var modules = string.Join(", ", standard.Select(function => Sql.Text(function.Module)).Distinct());
        return script.Replace(ScriptCondition, $"RDB$MODULE_NAME in ({modules})", StringComparison.Ordinal);
    }

    /// <summary>The names the script knows.</summary>
    public static HashSet<string> Replaceable(Engine target) =>
        System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(target.Folder, "misc", "upgrade", "v4.0", "udf_replace.sql")), @"RDB\$FUNCTION_NAME = '(\w+)'")
            .Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
}
