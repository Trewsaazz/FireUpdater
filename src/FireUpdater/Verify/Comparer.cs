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
        foreach (var (table, reason) in source.UnreadableTables.Concat(target.UnreadableTables)) Add(Severity.Error, $"Table {table}", $"cannot be read: {reason}");
        CompareTables("Table", source.Tables, target.Tables, Severity.Error, Add);
        CompareTables("Computed columns of", source.Computed, target.Computed, Severity.Warning, Add);
        if (source.Views.Count > 0 && target.Views.Count > 0) CompareTables("View", source.Views, target.Views, Severity.Warning, Add);
        CompareNumbers("Generator", source.Generators, target.Generators, Add);
        CompareNumbers("Counter of identity column", source.Identities, target.Identities, Add);
        CompareObjects(source, target, replacedFunctions, Add);
        CompareSettings(source, target, Add);
        return differences;
    }

    /// <summary>What is around the data. Nothing here is lost data, but the user should not find out by surprise.</summary>
    private static void CompareSettings(Fingerprint source, Fingerprint target, Action<Severity, string, string> add)
    {
        if (source.Owner != target.Owner && source.Owner != "")
            add(Severity.Warning, "Owner", $"was {source.Owner}, is {target.Owner}. A database on a server belongs to the login that creates it: use --to-user {source.Owner} to keep the owner");
        if (source.PageSize != target.PageSize) add(Severity.Note, "Page size", $"was {source.PageSize / 1024} KB, is {target.PageSize / 1024} KB. Smaller pages limit how long an index key can be");
        if (source.ForcedWrites != target.ForcedWrites) add(Severity.Warning, "Forced writes", $"were {(source.ForcedWrites ? "on" : "off")}, are {(target.ForcedWrites ? "on" : "off")}");
        if (source.SweepInterval != target.SweepInterval) add(Severity.Warning, "Sweep interval", $"was {source.SweepInterval}, is {target.SweepInterval}");
        if (source.Shadows > target.Shadows) add(Severity.Warning, "Shadow", "was not made again. Create it on the new server with CREATE SHADOW, if it is still wanted");
        var lost = source.SystemPermissions.Except(target.SystemPermissions).ToList();
        if (lost.Count > 0) add(Severity.Warning, "Permissions on system tables", $"are not kept by a restore: {string.Join("; ", lost)}. Everyone may read system tables from Firebird 3.0 on, and nobody may change them");
    }

    private static void CompareTables(string kind, List<TableFingerprint> source, List<TableFingerprint> target, Severity severity, Action<Severity, string, string> add)
    {
        var remaining = target.ToDictionary(table => table.Name, StringComparer.Ordinal);
        foreach (var before in source)
        {
            if (!remaining.Remove(before.Name, out var after)) add(severity, $"{kind} {before.Name}", "is missing");
            else if (before.Error == FingerprintReader.TooSlow || after.Error == FingerprintReader.TooSlow) add(Severity.Note, $"{kind} {before.Name}", "was not compared, because it takes too long to open");
            else if (before.Error == FingerprintReader.CanChange || after.Error == FingerprintReader.CanChange)
                add(Severity.Note, $"{kind} {before.Name}", "were not compared, because calculating them can raise a generator, and a database on a server must not change by being read");
            else if (before.Error is not null) add(Severity.Note, $"{kind} {before.Name}", $"could not be calculated before the upgrade either: {before.Error}");
            else if (after.Error is not null) add(severity, $"{kind} {before.Name}", $"cannot be calculated: {after.Error}");
            else if (before.Rows != after.Rows) add(severity, $"{kind} {before.Name}", $"has {after.Rows:N0} rows instead of {before.Rows:N0}");
            else if (before.Hash != after.Hash) add(severity, $"{kind} {before.Name}", severity == Severity.Error ? "has different values" : "give other values. They are calculated when read, not stored, usually with a function that was replaced");
        }
        foreach (var name in remaining.Keys) add(severity, $"{kind} {name}", "was not in the source");
    }

    private static void CompareNumbers(string kind, SortedDictionary<string, string> source, SortedDictionary<string, string> target, Action<Severity, string, string> add)
    {
        foreach (var (name, value) in source)
        {
            if (!target.TryGetValue(name, out var now)) add(Severity.Error, $"{kind} {name}", "is missing");
            else if (now != value) add(Severity.Error, $"{kind} {name}", $"is at {now} instead of {value}");
        }
    }

    private static void CompareObjects(Fingerprint source, Fingerprint target, IReadOnlyCollection<string> replacedFunctions, Action<Severity, string, string> add)
    {
        var freed = 0;
        var needed = source.NeededLengths();
        var widened = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in replacedFunctions) add(Severity.Note, $"Function {name}", "was in an old external library and has been replaced");

        foreach (var (key, before) in source.Objects)
        {
            var (table, name) = Split(key);
            if (IsReplacedFunction(table, name)) continue;
            var what = $"{ObjectReader.Describe(table)} {name.Replace(ObjectReader.Separator, '.')}".TrimEnd();
            if (!target.Objects.TryGetValue(key, out var after))
            {
                if (table == "RDB$USER_PRIVILEGES" && IsForDroppedFunction(before)) continue;
                if (IsOnSystemTable(before)) add(Severity.Warning, what, "was on a system table, which newer versions do not allow");
                else add(Severity.Error, what, "is missing");
                continue;
            }
            foreach (var column in before.Keys.Union(after.Keys))
            {
                if (!source.ObjectColumns.Contains($"{table}.{column}") || !target.ObjectColumns.Contains($"{table}.{column}")) continue;
                var isNumber = source.NumberColumns.Contains($"{table}.{column}");
                var old = Plain(before.GetValueOrDefault(column), isNumber);
                var now = Plain(after.GetValueOrDefault(column), isNumber);
                if (old != now && source.CodeColumns.Contains(column))
                {
                    if (before.ContainsKey(SourceOf(column))) add(Severity.Warning, what, "was compiled differently, although its source is the same. That is right when it was compiled again since");
                    else add(Severity.Error, what, "has other compiled code, and there is no source to compare");
                }
                else if (old != now && column == "RDB$SPECIFIC_ATTRIBUTES" && WithoutVersions(old) == WithoutVersions(now))
                    add(Severity.Note, what, "sorts by the Unicode version of the new Firebird, which can order rare characters differently");
                else if (old != now && table == "RDB$FIELDS" && column == "RDB$CHARACTER_SET_ID" && old == "2" && now is "" or "0" && source.Tables.Any(table => table.AccentedAscii.Count > 0)) freed++;
                else if (old != now && table == "RDB$FIELDS" && needed.TryGetValue(name, out var length) && now == (column switch { "RDB$CHARACTER_LENGTH" => $"{length.Letters}", "RDB$FIELD_LENGTH" => $"{length.Bytes}", _ => null })) widened.Add(name);
                else if (old != now) add(Severity.Error, what, $"{column[4..].ToLowerInvariant().Replace('_', ' ')} was {Show(old)}, is {Show(now)}");
            }
        }

        if (widened.Count > 0) add(Severity.Note, Words.Count(widened.Count, "column or domain", "columns and domains"), "are as long as the longest text in them now, which was longer than declared");
        if (freed > 0) add(Severity.Note, Words.Count(freed, "column or domain in ASCII", "columns and domains in ASCII"), "have no character set now, because there are accented letters in them");
        var newPermissions = 0;
        var parameterTypes = new Lazy<HashSet<string>>(() => target.Objects.Where(row => row.Key.StartsWith("RDB$FUNCTION_ARGUMENTS ", StringComparison.Ordinal) && IsReplacedFunction("RDB$FUNCTION_ARGUMENTS", Split(row.Key).Name))
            .Select(row => row.Value.GetValueOrDefault("RDB$FIELD_SOURCE", "")).ToHashSet(StringComparer.Ordinal));
        foreach (var key in target.Objects.Keys.Where(key => !source.Objects.ContainsKey(key)))
        {
            var (table, name) = Split(key);
            if (table == "RDB$USER_PRIVILEGES" && IsNewKindOfPermission(target.Objects[key])) newPermissions++;
            else if (table == "RDB$PUBLICATIONS" && !source.ObjectColumns.Contains("RDB$PUBLICATIONS.RDB$ACTIVE_FLAG")) { } // every database of 4.0 has one
            // The built-in versions of old functions come with their own parameter types and one helper function.
            else if (IsReplacedFunction(table, name) || (table == "RDB$FIELDS" && parameterTypes.Value.Contains(name))) { }
            else if (table == "RDB$USER_PRIVILEGES" && target.Objects[key].GetValueOrDefault("RDB$OBJECT_TYPE") == "15" && replacedFunctions.Contains(target.Objects[key].GetValueOrDefault("RDB$RELATION_NAME", ""))) { }
            else add(Severity.Error, $"{ObjectReader.Describe(table)} {name.Replace(ObjectReader.Separator, '.')}", "was not in the source");
        }
        if (newPermissions > 0) add(Severity.Note, "Permissions", $"were added in {newPermissions:N0} places that needed none before Firebird 3.0");

        // Firebird 3.0 brought permission to use a domain, exception or generator and to run an external function, and
        // later versions one for character sets and collations. A restore grants it to the owner and to everyone, who could
        // use them before.
        bool IsNewKindOfPermission(SortedDictionary<string, string> permission) => permission.GetValueOrDefault("RDB$USER") is { } user && (user == "PUBLIC" || user == target.Owner) && permission.GetValueOrDefault("RDB$PRIVILEGE") switch
        {
            "G" => source.IsBefore30 || permission.GetValueOrDefault("RDB$OBJECT_TYPE") is "11" or "17",
            "X" => source.IsBefore30 && permission.GetValueOrDefault("RDB$OBJECT_TYPE") == "15",
            _ => false,
        };

        static string SourceOf(string codeColumn) => codeColumn == "RDB$DEFAULT_VALUE" ? "RDB$DEFAULT_SOURCE" : codeColumn.Replace("_BLR", "_SOURCE", StringComparison.Ordinal);

        bool IsOnSystemTable(SortedDictionary<string, string> row)
        {
            var index = row.GetValueOrDefault("RDB$INDEX_NAME") is { } name && source.Objects.TryGetValue($"RDB$INDICES {name}", out var found) ? found : row;
            return index.GetValueOrDefault("RDB$RELATION_NAME") is { } relation && relation.Contains('$', StringComparison.Ordinal) && !source.Objects.ContainsKey($"RDB$RELATIONS {relation}");
        }

        // The built-in function that took its place needs no permission.
        bool IsForDroppedFunction(SortedDictionary<string, string> permission) =>
            permission.GetValueOrDefault("RDB$OBJECT_TYPE") == "15" && permission.GetValueOrDefault("RDB$RELATION_NAME") is { } function
            && replacedFunctions.Contains(function) && !target.Objects.ContainsKey($"RDB$FUNCTIONS {function}");

        static (string Table, string Name) Split(string key) => (key[..key.IndexOf(' ')], key[(key.IndexOf(' ') + 1)..]);

        bool IsReplacedFunction(string table, string name) => table is "RDB$FUNCTIONS" or "RDB$FUNCTION_ARGUMENTS" && replacedFunctions.Contains(name.Split(ObjectReader.Separator)[0]);
    }

    /// <summary>Versions differ in whether they leave a flag empty or write 0, and a text empty or write nothing in it.</summary>
    private static string Plain(string? value, bool isNumber) => value is null or "" ? isNumber ? "0" : "" : value;

    /// <summary>A collation's attributes without the versions that the engine notes there itself.</summary>
    private static string WithoutVersions(string attributes) =>
        string.Join(';', attributes.Split(';').Where(part => !part.StartsWith("COLL-VERSION=", StringComparison.Ordinal) && !part.StartsWith("ICU-VERSION=", StringComparison.Ordinal)));

    private static string Show(string value) => value is "0" or "" ? "empty" : $"\"{(value.Length > 120 ? value[..120] + "…" : value)}\"";
}
