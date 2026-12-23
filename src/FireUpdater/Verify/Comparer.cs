namespace FireUpdater.Verify;

internal enum Severity
{
    /// <summary>Expected, or without effect on the data. Listed in the report only.</summary>
    Note,

    /// <summary>The user should know, but nothing was lost.</summary>
    Warning,

    /// <summary>Not identical.</summary>
    Error,
}

internal sealed record Difference(Severity Severity, string What, string Detail);

/// <summary>Compares two fingerprints. Everything that is not known to be harmless is an error.</summary>
internal static class Comparer
{
    /// <param name="replacedFunctions">Functions the upgrade replaced on purpose.</param>
    public static List<Difference> Compare(Fingerprint source, Fingerprint target, IReadOnlyCollection<string> replacedFunctions)
    {
        var differences = new List<Difference>();
        void Add(Severity severity, string what, string detail) => differences.Add(new Difference(severity, what, detail));

        if (source.Dialect != target.Dialect) Add(Severity.Error, "SQL dialect", $"{source.Dialect} became {target.Dialect}");
        CompareTables(source.Tables, target.Tables, Severity.Error, Add);
        CompareTables(source.Computed, target.Computed, Severity.Warning, Add);
        CompareGenerators(source, target, Add);
        CompareObjects(source, target, replacedFunctions, Add);
        return differences;
    }

    private static void CompareTables(List<TableFingerprint> source, List<TableFingerprint> target, Severity severity, Action<Severity, string, string> add)
    {
        var kind = severity == Severity.Error ? "Table" : "Computed columns of";
        var remaining = target.ToDictionary(table => table.Name, StringComparer.Ordinal);
        foreach (var before in source)
        {
            if (!remaining.Remove(before.Name, out var after)) add(severity, $"{kind} {before.Name}", "is missing");
            else if (before.Error is not null) add(Severity.Note, $"{kind} {before.Name}", $"could not be calculated before the upgrade either: {before.Error}");
            else if (after.Error is not null) add(severity, $"{kind} {before.Name}", $"cannot be calculated: {after.Error}");
            else if (before.Rows != after.Rows) add(severity, $"{kind} {before.Name}", $"has {after.Rows:N0} rows instead of {before.Rows:N0}");
            else if (before.Hash != after.Hash) add(severity, $"{kind} {before.Name}", severity == Severity.Error ? "has different values" : "give other values. They are calculated when read, not stored, usually with a function that was replaced");
        }
        foreach (var name in remaining.Keys) add(severity, $"{kind} {name}", "was not in the source");
    }

    private static void CompareGenerators(Fingerprint source, Fingerprint target, Action<Severity, string, string> add)
    {
        foreach (var (name, value) in source.Generators)
        {
            if (!target.Generators.TryGetValue(name, out var now)) add(Severity.Error, $"Generator {name}", "is missing");
            else if (now != value) add(Severity.Error, $"Generator {name}", $"is at {now} instead of {value}");
        }
    }

    private static void CompareObjects(Fingerprint source, Fingerprint target, IReadOnlyCollection<string> replacedFunctions, Action<Severity, string, string> add)
    {
        foreach (var name in replacedFunctions) add(Severity.Note, $"Function {name}", "was in an old external library and has been replaced");

        foreach (var (key, before) in source.Objects)
        {
            var (table, name) = Split(key);
            if (IsReplacedFunction(table, name)) continue;
            var what = $"{ObjectReader.Describe(table)} {name.Replace('|', '.')}".TrimEnd();
            if (!target.Objects.TryGetValue(key, out var after))
            {
                if (table == "RDB$USER_PRIVILEGES" && IsForDroppedFunction(before)) continue;
                add(Severity.Error, what, "is missing");
                continue;
            }
            foreach (var column in before.Keys.Union(after.Keys))
            {
                if (!source.ObjectColumns.Contains($"{table}.{column}") || !target.ObjectColumns.Contains($"{table}.{column}")) continue;
                var old = Plain(before.GetValueOrDefault(column));
                var now = Plain(after.GetValueOrDefault(column));
                if (old != now && column == "RDB$SPECIFIC_ATTRIBUTES" && WithoutVersions(old) == WithoutVersions(now))
                    add(Severity.Note, what, "sorts by the Unicode version of the new Firebird, which can order rare characters differently");
                else if (old != now) add(Severity.Error, what, $"{column[4..].ToLowerInvariant().Replace('_', ' ')} was {Show(old)}, is {Show(now)}");
            }
        }

        var isBefore30 = source.EngineVersion.Contains("V2.", StringComparison.Ordinal);
        var newPermissions = 0;
        foreach (var key in target.Objects.Keys.Where(key => !source.Objects.ContainsKey(key)))
        {
            var (table, name) = Split(key);
            if (table == "RDB$USER_PRIVILEGES" && IsNewKindOfPermission(target.Objects[key])) newPermissions++;
            // The built-in versions of old functions come with their own parameter types and one helper function.
            else if (replacedFunctions.Count > 0 && (table is "RDB$FUNCTIONS" or "RDB$FUNCTION_ARGUMENTS" || (table == "RDB$FIELDS" && name.StartsWith("RDB$", StringComparison.Ordinal)))) { }
            else if (replacedFunctions.Count > 0 && table == "RDB$USER_PRIVILEGES" && target.Objects[key].GetValueOrDefault("RDB$RELATION_NAME") == "BOOLEANISLEAPYEAR") { }
            else add(Severity.Error, $"{ObjectReader.Describe(table)} {name.Replace('|', '.')}", "was not in the source");
        }
        if (newPermissions > 0) add(Severity.Note, "Permissions", $"were added in {newPermissions:N0} places that needed none before Firebird 3.0");

        // Firebird 3.0 brought permission to use a domain, exception or generator and to run an external function, and
        // later versions one for character sets and collations. A restore grants it to everyone, who could use them before.
        bool IsNewKindOfPermission(SortedDictionary<string, string> permission) => permission.GetValueOrDefault("RDB$PRIVILEGE") switch
        {
            "G" => isBefore30 || permission.GetValueOrDefault("RDB$OBJECT_TYPE") is "11" or "17",
            "X" => isBefore30 && permission.GetValueOrDefault("RDB$OBJECT_TYPE") == "15",
            _ => false,
        };

        // The built-in function that took its place needs no permission.
        bool IsForDroppedFunction(SortedDictionary<string, string> permission) =>
            permission.GetValueOrDefault("RDB$OBJECT_TYPE") == "15" && permission.GetValueOrDefault("RDB$RELATION_NAME") is { } function
            && replacedFunctions.Contains(function) && !target.Objects.ContainsKey($"RDB$FUNCTIONS {function}");

        static (string Table, string Name) Split(string key) => (key[..key.IndexOf(' ')], key[(key.IndexOf(' ') + 1)..]);

        bool IsReplacedFunction(string table, string name) => table is "RDB$FUNCTIONS" or "RDB$FUNCTION_ARGUMENTS" && replacedFunctions.Contains(name.Split('|')[0]);
    }

    /// <summary>Versions differ in whether they leave a flag or text empty or write 0 or nothing in it.</summary>
    private static string Plain(string? value) => value is null or "" ? "0" : value;

    /// <summary>A collation's attributes without the versions that the engine notes there itself.</summary>
    private static string WithoutVersions(string attributes) =>
        Plain(string.Join(';', attributes.Split(';').Where(part => !part.StartsWith("COLL-VERSION=", StringComparison.Ordinal) && !part.StartsWith("ICU-VERSION=", StringComparison.Ordinal))));

    private static string Show(string value) => value is "0" ? "empty" : $"\"{(value.Length > 120 ? value[..120] + "…" : value)}\"";
}
