using System.Security.Cryptography;
using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Verify;

/// <summary>
/// Reads the structure of a database from its system tables. Every column is taken except those listed as
/// internal, so what a later Firebird version adds is compared without a change here.
/// </summary>
internal sealed class ObjectReader(Database database, Encoding? encoding, bool onlyWrong, Fingerprint result)
{
    /// <param name="Key">The columns that name a row.</param>
    /// <param name="Internal">Columns whose values are the engine's own business: numbering, caches, statistics.</param>
    private sealed record SystemTable(string Name, string[] Key, string[] Internal);

    /// <summary>Between the names in a key. A name can hold any character a person can type.</summary>
    public const char Separator = '\u001F';

    private sealed record SystemColumn(string Name, int Charset, bool IsCode = false);

    private const int Octets = 1, UnicodeFss = 3, Utf8 = 4, Blob = 261, TextBlob = 1, CodeBlob = 2;

    private static readonly SystemTable[] Tables =
    [
        new("RDB$DATABASE", [], ["RDB$RELATION_ID", "RDB$SECURITY_CLASS"]),
        new("RDB$RELATIONS", ["RDB$RELATION_NAME"], ["RDB$RELATION_ID", "RDB$DBKEY_LENGTH", "RDB$FORMAT", "RDB$FIELD_ID", "RDB$SECURITY_CLASS", "RDB$RUNTIME", "RDB$DEFAULT_CLASS", "RDB$FLAGS"]),
        new("RDB$RELATION_FIELDS", ["RDB$RELATION_NAME", "RDB$FIELD_NAME"], ["RDB$FIELD_ID", "RDB$SECURITY_CLASS", "RDB$VIEW_CONTEXT"]),
        new("RDB$FIELDS", ["RDB$FIELD_NAME"], ["RDB$SECURITY_CLASS"]),
        new("RDB$FIELD_DIMENSIONS", ["RDB$FIELD_NAME", "RDB$DIMENSION"], []),
        new("RDB$VIEW_RELATIONS", ["RDB$VIEW_NAME", "RDB$RELATION_NAME", "RDB$CONTEXT_NAME"], ["RDB$VIEW_CONTEXT"]),
        new("RDB$INDICES", ["RDB$INDEX_NAME"], ["RDB$INDEX_ID", "RDB$STATISTICS"]),
        new("RDB$INDEX_SEGMENTS", ["RDB$INDEX_NAME", "RDB$FIELD_NAME"], ["RDB$STATISTICS"]),
        new("RDB$RELATION_CONSTRAINTS", ["RDB$CONSTRAINT_NAME"], []),
        new("RDB$REF_CONSTRAINTS", ["RDB$CONSTRAINT_NAME"], []),
        new("RDB$CHECK_CONSTRAINTS", ["RDB$CONSTRAINT_NAME", "RDB$TRIGGER_NAME"], []),
        new("RDB$TRIGGERS", ["RDB$TRIGGER_NAME"], ["RDB$FLAGS"]),
        new("RDB$TRIGGER_MESSAGES", ["RDB$TRIGGER_NAME", "RDB$MESSAGE_NUMBER"], []),
        new("RDB$PROCEDURES", ["RDB$PACKAGE_NAME", "RDB$PROCEDURE_NAME"], ["RDB$PROCEDURE_ID", "RDB$SECURITY_CLASS"]),
        new("RDB$PROCEDURE_PARAMETERS", ["RDB$PACKAGE_NAME", "RDB$PROCEDURE_NAME", "RDB$PARAMETER_NAME", "RDB$PARAMETER_TYPE"], []),
        new("RDB$FUNCTIONS", ["RDB$PACKAGE_NAME", "RDB$FUNCTION_NAME"], ["RDB$FUNCTION_ID", "RDB$SECURITY_CLASS"]),
        new("RDB$FUNCTION_ARGUMENTS", ["RDB$PACKAGE_NAME", "RDB$FUNCTION_NAME", "RDB$ARGUMENT_POSITION"], ["RDB$CHARACTER_LENGTH"]), // follows from the length, and gbak leaves it out
        new("RDB$PACKAGES", ["RDB$PACKAGE_NAME"], ["RDB$SECURITY_CLASS"]),
        new("RDB$GENERATORS", ["RDB$GENERATOR_NAME"], ["RDB$GENERATOR_ID", "RDB$SECURITY_CLASS"]),
        new("RDB$EXCEPTIONS", ["RDB$EXCEPTION_NAME"], ["RDB$EXCEPTION_NUMBER", "RDB$SECURITY_CLASS"]),
        new("RDB$ROLES", ["RDB$ROLE_NAME"], ["RDB$SECURITY_CLASS"]),
        new("RDB$USER_PRIVILEGES", ["RDB$USER", "RDB$USER_TYPE", "RDB$PRIVILEGE", "RDB$RELATION_NAME", "RDB$OBJECT_TYPE", "RDB$FIELD_NAME"], []),
        new("RDB$FILTERS", ["RDB$FUNCTION_NAME"], ["RDB$SECURITY_CLASS"]),
        new("RDB$COLLATIONS", ["RDB$COLLATION_NAME"], ["RDB$COLLATION_ID", "RDB$SECURITY_CLASS"]),
        new("RDB$CHARACTER_SETS", ["RDB$CHARACTER_SET_NAME"], ["RDB$SECURITY_CLASS", "RDB$NUMBER_OF_CHARACTERS", "RDB$FUNCTION_NAME", "RDB$FORM_OF_USE"]),
        new("RDB$TYPES", ["RDB$FIELD_NAME", "RDB$TYPE"], []),
        new("RDB$PUBLICATIONS", ["RDB$PUBLICATION_NAME"], ["RDB$SYSTEM_FLAG"]), // the engine's own row says whether replication is on
        new("RDB$PUBLICATION_TABLES", ["RDB$PUBLICATION_NAME", "RDB$TABLE_NAME"], []),
        new("RDB$AUTH_MAPPING", ["RDB$MAP_NAME"], []),
    ];

    public void Read()
    {
        var columns = ReadColumns();
        foreach (var table in Tables)
            if (columns.TryGetValue(table.Name, out var available)) ReadTable(table, available);
        RemoveSystemRows();
        ReadGenerators();
        if (columns["RDB$RELATION_FIELDS"].Any(column => column.Name == "RDB$GENERATOR_NAME")) ReadIdentities();
        ReadExternalFunctions(columns["RDB$FUNCTIONS"]);
    }

    private Dictionary<string, List<SystemColumn>> ReadColumns()
    {
        var columns = new Dictionary<string, List<SystemColumn>>(StringComparer.Ordinal);
        using var rows = database.Query("""
            select rf.rdb$relation_name, rf.rdb$field_name, coalesce(f.rdb$field_sub_type, 0), f.rdb$field_type, coalesce(f.rdb$character_set_id, 0)
            from rdb$relation_fields rf join rdb$fields f on f.rdb$field_name = rf.rdb$field_source
            where rf.rdb$relation_name starting with 'RDB$'
            """);
        while (rows.Read())
        {
            // The other blobs are the engine's own: debug data, permissions as a list, formats.
            var isCode = rows.Number(3) == Blob && rows.Number(2) == CodeBlob;
            if (rows.Number(3) == Blob && rows.Number(2) != TextBlob && !isCode) continue;
            var table = rows.Text(0)!;
            if (!columns.TryGetValue(table, out var list)) columns[table] = list = [];
            // The character set of a text blob is not always filled in, but these hold names and code like the rest.
            list.Add(new SystemColumn(rows.RawName(1), rows.Number(3) == Blob ? UnicodeFss : (int)rows.Number(4), isCode));
            if (isCode) result.CodeColumns.Add(rows.Text(1)!);
        }
        return columns;
    }

    private void ReadTable(SystemTable table, List<SystemColumn> available)
    {
        var columns = available.Where(column => !table.Internal.Contains(column.Name)).OrderBy(column => column.Name, StringComparer.Ordinal).ToArray();
        foreach (var column in columns) result.ObjectColumns.Add($"{table.Name}.{column.Name}");
        using var rows = database.Query($"select {string.Join(", ", columns.Select(column => Sql.Quote(column.Name)))} from {table.Name}");
        for (var i = 0; i < columns.Length; i++)
            if (rows.Columns[i].Type is not (SqlType.Blob or SqlType.Text or SqlType.Varying)) result.NumberColumns.Add($"{table.Name}.{columns[i].Name}");
        while (rows.Read())
        {
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var raw = new List<(string Column, byte[] Bytes)>();
            for (var i = 0; i < columns.Length; i++)
            {
                if (rows.IsNull(i)) continue;
                var correctedBefore = result.RepairedNames;
                values[columns[i].Name] = rows.Columns[i].Type switch
                {
                    SqlType.Blob when columns[i].IsCode => Hash(LegacyFunctions.WithDeclaredCalls(database.ReadBlob(rows.BlobId(i)))),
                    SqlType.Blob => Decode(database.ReadBlob(rows.BlobId(i)), columns[i], raw),
                    SqlType.Text or SqlType.Varying => Decode(rows.Bytes(i), columns[i], raw).TrimEnd(' ', '\0'),
                    _ => rows.Text(i)!,
                };
                // Comments and code are blobs. The engine makes the names with SQL$ itself.
                if (result.RepairedNames > correctedBefore && rows.Columns[i].Type != SqlType.Blob && columns[i].Name != "RDB$EXTERNAL_FILE" && !values[columns[i].Name].StartsWith("SQL$", StringComparison.Ordinal))
                    result.CorrectedNames.Add(values[columns[i].Name]);
                // Correcting makes a name longer: an accented letter takes two bytes in UTF-8. The engine describes such a
                // column as three bytes a letter, but keeps to one.
                if (onlyWrong && encoding is not null && rows.Columns[i].Type != SqlType.Blob && columns[i].Charset == UnicodeFss && Encoding.UTF8.GetByteCount(values[columns[i].Name]) > rows.Columns[i].Length / 3)
                    result.TooLongNames.Add(values[columns[i].Name]);
            }
            // The right to create tables, for example, is one on SQL$TABLES. 4.0 gave these kinds other numbers; the name says the same.
            if (table.Name == "RDB$USER_PRIVILEGES" && values.GetValueOrDefault("RDB$RELATION_NAME", "").StartsWith("SQL$", StringComparison.Ordinal) && int.Parse(values.GetValueOrDefault("RDB$OBJECT_TYPE", "0")) >= FirstKindOfObjects)
                values.Remove("RDB$OBJECT_TYPE");
            var key = string.Join(Separator, table.Key.Select(column => values.GetValueOrDefault(column, ""))).TrimStart(Separator);
            foreach (var (column, bytes) in raw)
                result.MalformedNames.Add(new MalformedText($"{$"{Describe(table.Name)} {key.Replace(Separator, '.')}".TrimEnd()}, {column[4..].ToLowerInvariant().Replace('_', ' ')}", bytes));
            foreach (var (column, value) in values.ToList())
                if (value.Length > 400) values[column] = $"{value.Length} characters, sha256 {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))}";
            // Permissions can repeat with another grantor.
            var unique = $"{table.Name} {key}";
            for (var copy = 2; result.Objects.ContainsKey(unique); copy++) unique = $"{table.Name} {key} #{copy}";
            result.Objects[unique] = values;
        }
    }

    /// <summary>In what every new database of 5.0 allows, and none before.</summary>
    private const string DefaultRole = "SQL$DEFAULT";
    private const int FirstKindOfObjects = 20;

    private static string Hash(byte[] code) => $"{code.Length} bytes, sha256 {Convert.ToHexStringLower(SHA256.HashData(code))}";

    private string Decode(ReadOnlySpan<byte> bytes, SystemColumn column, List<(string, byte[])> malformed)
    {
        if (column.Charset == Octets) return Convert.ToHexString(bytes);
        if (Ascii.IsValid(bytes)) return Encoding.ASCII.GetString(bytes);
        // Exception messages have no character set in any version: a restore copies them byte for byte.
        if (column.Charset is not (UnicodeFss or Utf8)) return Encoding.Latin1.GetString(bytes);
        var valid = TextRepair.IsValidUtf8(bytes);
        if (valid) result.NamesAlreadyUtf8++;
        else if (TextRepair.JoinHalves(bytes) is { } joined)
        {
            result.SplitNames++;
            return Encoding.UTF8.GetString(joined);
        }
        if (encoding is not null && !(valid && onlyWrong) && TextRepair.TryDecode(encoding, bytes, out var text))
        {
            if (!valid) result.RepairedNames++;
            return text;
        }
        if (!valid) malformed.Add((column.Name, bytes.ToArray()));
        return TextRepair.Lenient(bytes);
    }

    /// <summary>Drops what every new database has, and rows that only describe such things.</summary>
    private void RemoveSystemRows()
    {
        // Go by the flag: nothing stops a user from calling a table RDB$SOMETHING.
        HashSet<string> Named(bool byUser, params string[] tables) => result.Objects.Where(row => tables.Contains(row.Key[..row.Key.IndexOf(' ')]) && row.Value.GetValueOrDefault("RDB$SYSTEM_FLAG", "0") == "0" == byUser)
            .Select(row => row.Key[(row.Key.IndexOf(' ') + 1)..].Split(Separator)[^1]).ToHashSet(StringComparer.Ordinal);
        var systemTables = Named(false, "RDB$RELATIONS");
        var systemFunctions = Named(false, "RDB$FUNCTIONS");
        var systemTriggers = result.Objects.Where(row => row.Key.StartsWith("RDB$TRIGGERS ", StringComparison.Ordinal) && row.Value.GetValueOrDefault("RDB$SYSTEM_FLAG") == "1").Select(row => row.Key["RDB$TRIGGERS ".Length..]).ToHashSet(StringComparer.Ordinal);
        var usersOwn = Named(true, "RDB$RELATIONS", "RDB$PROCEDURES", "RDB$FUNCTIONS", "RDB$PACKAGES", "RDB$EXCEPTIONS", "RDB$GENERATORS", "RDB$ROLES");

        bool IsUserObject(string table, SortedDictionary<string, string> row)
        {
            string Get(string column) => row.GetValueOrDefault(column, "");
            // Check constraints and foreign keys are kept by triggers with their own flag values.
            if (table != "RDB$TRIGGERS" && Get("RDB$SYSTEM_FLAG") is not ("" or "0")) return false;
            return table switch
            {
                "RDB$TRIGGERS" => Get("RDB$SYSTEM_FLAG") != "1",
                "RDB$TRIGGER_MESSAGES" => !systemTriggers.Contains(Get("RDB$TRIGGER_NAME")),
                "RDB$RELATION_FIELDS" or "RDB$RELATION_CONSTRAINTS" => !systemTables.Contains(Get("RDB$RELATION_NAME")),
                "RDB$INDEX_SEGMENTS" => result.Objects.TryGetValue($"RDB$INDICES {Get("RDB$INDEX_NAME")}", out var index) && index.GetValueOrDefault("RDB$SYSTEM_FLAG", "0") == "0",
                "RDB$USER_PRIVILEGES" => Get("RDB$RELATION_NAME") != "" && !IsOnSystemObject(Get("RDB$RELATION_NAME")) && Get("RDB$RELATION_NAME") != DefaultRole,
                "RDB$FUNCTION_ARGUMENTS" => Get("RDB$PACKAGE_NAME") != "" || !systemFunctions.Contains(Get("RDB$FUNCTION_NAME")),
                "RDB$VIEW_RELATIONS" => !systemTables.Contains(Get("RDB$VIEW_NAME")),
                _ => true,
            };
        }

        // Domains and character sets have no mark of their own in this list, so the rest goes by the engine's prefixes.
        bool IsOnSystemObject(string name) => !usersOwn.Contains(name) && (name.StartsWith("RDB$", StringComparison.Ordinal) || name.StartsWith("MON$", StringComparison.Ordinal) || name.StartsWith("SEC$", StringComparison.Ordinal));

        foreach (var row in result.Objects.Where(row => row.Key.StartsWith("RDB$USER_PRIVILEGES ", StringComparison.Ordinal)).Select(row => row.Value))
            if (systemTables.Contains(row.GetValueOrDefault("RDB$RELATION_NAME", "")) && row.GetValueOrDefault("RDB$USER", "") is not ("PUBLIC" or "SYSDBA") and var user && user != result.Owner)
                result.SystemPermissions.Add($"{user}: {DescribePrivilege(row.GetValueOrDefault("RDB$PRIVILEGE", ""))} on {row["RDB$RELATION_NAME"]}");

        foreach (var key in result.Objects.Where(row => !IsUserObject(row.Key[..row.Key.IndexOf(' ')], row.Value)).Select(row => row.Key).ToList())
            result.Objects.Remove(key);
    }

    private void ReadGenerators()
    {
        var names = new List<string>();
        using (var rows = database.Query("select rdb$generator_name from rdb$generators where coalesce(rdb$system_flag, 0) = 0"))
            while (rows.Read()) names.Add(rows.RawName(0));
        foreach (var name in names)
            result.Generators[Display(name)] = database.Scalar($"select gen_id({Sql.Quote(name)}, 0) from rdb$database") ?? "";
    }

    private static string DescribePrivilege(string letter) => letter switch { "S" => "SELECT", "I" => "INSERT", "U" => "UPDATE", "D" => "DELETE", "R" => "REFERENCES", _ => letter };

    /// <summary>An identity column has a generator of its own, which is marked as the engine's.</summary>
    private void ReadIdentities()
    {
        var columns = new List<(string Table, string Column, string Generator)>();
        using (var rows = database.Query("select rdb$relation_name, rdb$field_name, rdb$generator_name from rdb$relation_fields where rdb$generator_name is not null"))
            while (rows.Read()) columns.Add((rows.RawName(0), rows.RawName(1), rows.RawName(2)));
        foreach (var (table, column, generator) in columns)
            result.Identities[$"{Display(table)}.{Display(column)}"] = database.Scalar($"select gen_id({Sql.Quote(generator)}, 0) from rdb$database") ?? "";
    }

    private string Display(string raw) => Decode(Encoding.Latin1.GetBytes(raw), new SystemColumn("", UnicodeFss), []);

    private void ReadExternalFunctions(List<SystemColumn> columns)
    {
        var functions = new List<(string Name, string Module, string Entry, int Return)>();
        var flag = columns.Any(column => column.Name == "RDB$SYSTEM_FLAG") ? "coalesce(rdb$system_flag, 0) = 0 and" : "";
        using (var rows = database.Query($"select rdb$function_name, rdb$module_name, rdb$entrypoint, rdb$return_argument from rdb$functions where {flag} rdb$module_name is not null"))
            while (rows.Read()) functions.Add((rows.RawName(0), rows.Text(1)!, rows.Text(2) ?? "", (int)rows.Number(3)));
        var plugins = new List<(string Name, string Engine, string Entry)>();
        // Firebird brings the plug-in of its own replacements for ib_udf and fbudf along.
        if (columns.Any(column => column.Name == "RDB$ENGINE_NAME"))
            using (var rows = database.Query($"select rdb$function_name, rdb$engine_name, rdb$entrypoint from rdb$functions where {flag} rdb$engine_name is not null and rdb$package_name is null and rdb$entrypoint not starting with '{PluginOfFirebird}'"))
                while (rows.Read()) plugins.Add((rows.RawName(0), rows.Text(1)!, rows.Text(2) ?? ""));
        if (functions.Count + plugins.Count == 0) return;
        var usersOf = ReadUsers();
        foreach (var (name, engine, entry) in plugins)
            result.PluginColumns.AddRange(UsersOf(name).Where(user => user.StartsWith(InColumn, StringComparison.Ordinal)).Select(user => $"{user[InColumn.Length..]} calls {Display(name)} ({engine}: {entry})"));
        foreach (var (name, module, entry, returned) in functions)
        {
            var users = UsersOf(name);
            var arguments = new List<FunctionArgument>();
            using var parts = database.Query($"select a.rdb$argument_position, a.rdb$field_type, a.rdb$field_length, a.rdb$field_scale, c.rdb$character_set_name, c.rdb$bytes_per_character, a.rdb$mechanism from rdb$function_arguments a left join rdb$character_sets c on c.rdb$character_set_id = a.rdb$character_set_id where a.rdb$function_name = {Sql.Text(name)} order by 1");
            while (parts.Read()) arguments.Add(new FunctionArgument((int)parts.Number(0), (int)parts.Number(1), (int)parts.Number(2), (int)parts.Number(3), parts.IsNull(4) ? null : parts.RawName(4), Math.Max(1, (int)parts.Number(5)), (int)parts.Number(6)));
            result.Functions.Add(new ExternalFunction(Display(name), module, entry, users) { Arguments = arguments, ReturnPosition = returned });
        }

        // An index or a column that reaches the function through other code fails just as one that calls it itself.
        List<string> UsersOf(string function)
        {
            var users = usersOf[(15, function)].Select(Describe).ToList();
            var found = usersOf[(15, function)].ToHashSet();
            for (var open = new Queue<(int Kind, string Name)>(found); open.TryDequeue(out var code);)
                foreach (var user in usersOf[(code.Kind switch { 1 => 0, 19 => 18, _ => code.Kind }, code.Name)].Where(found.Add))
                {
                    if (user.Kind is 3 or 6) users.Add($"{Describe(user)} through {Describe(code)}");
                    open.Enqueue(user);
                }
            return [.. users.Distinct()];
        }
    }

    /// <summary>How the users of a function name a computed column.</summary>
    public const string InColumn = "computed column ";

    /// <summary>Where the entry points of Firebird's own replacements for the old standard functions begin.</summary>
    public const string PluginOfFirebird = "udf_compat!";

    /// <summary>What uses an object, both as RDB$DEPENDENCIES has them. A view is under 0 like a table, and a package body under its package (18).</summary>
    private ILookup<(int Kind, string Name), (int Kind, string Name)> ReadUsers()
    {
        var computed = SideEffects.ComputedColumns(database);
        var uses = new HashSet<((int, string) Used, (int Kind, string Name) User)>();
        // Packages came with 3.0.
        var package = database.Scalar("select count(*) from rdb$relation_fields where rdb$relation_name = 'RDB$DEPENDENCIES' and rdb$field_name = 'RDB$PACKAGE_NAME'") == "0" ? "cast(null as char(31))" : "rdb$package_name";
        using var rows = database.Query($"select rdb$dependent_type, rdb$dependent_name, rdb$depended_on_type, rdb$depended_on_name, rdb$field_name, {package} from rdb$dependencies");
        while (rows.Read())
        {
            var (kind, name) = rows.IsNull(5) ? ((int)rows.Number(2), rows.RawName(3)) : (18, rows.RawName(5));
            uses.Add((kind == 0 && !rows.IsNull(4) && computed.TryGetValue((name, rows.RawName(4)), out var domain) ? (3, domain) : (kind == 1 ? 0 : kind, name), ((int)rows.Number(0), rows.RawName(1))));
        }
        return uses.OrderBy(use => use.User.Name, StringComparer.Ordinal).ThenBy(use => use.User.Kind).ToLookup(use => use.Used, use => use.User);
    }

    private string Describe((int Kind, string Name) dependent) => DescribeDependent(Display(dependent.Name), dependent.Kind);

    private string DescribeDependent(string name, int type) => type switch
    {
        0 => $"table {name}",
        1 => $"view {name}",
        2 => $"trigger {name}",
        3 => ComputedColumn(name) is var column && result.Objects.GetValueOrDefault($"RDB$RELATIONS {column.Split('.')[0]}")?.ContainsKey("RDB$VIEW_BLR") == true ? $"view {column.Split('.')[0]}" : InColumn + column,
        5 => $"procedure {name}",
        6 => $"index {name}",
        15 => $"function {name}",
        18 => $"package {name}",
        19 => $"package body {name}",
        _ => name,
    };

    private string ComputedColumn(string domain) =>
        result.Objects.Where(row => row.Key.StartsWith("RDB$RELATION_FIELDS ", StringComparison.Ordinal) && row.Value.GetValueOrDefault("RDB$FIELD_SOURCE") == domain)
            .Select(row => row.Key["RDB$RELATION_FIELDS ".Length..].Replace(Separator, '.')).FirstOrDefault(domain);

    /// <summary>"RDB$RELATION_FIELDS" as a person would say it.</summary>
    public static string Describe(string table) => table switch
    {
        "RDB$DATABASE" => "Database",
        "RDB$RELATIONS" => "Table",
        "RDB$RELATION_FIELDS" => "Column",
        "RDB$FIELDS" => "Domain",
        "RDB$FIELD_DIMENSIONS" => "Array bounds",
        "RDB$VIEW_RELATIONS" => "View source",
        "RDB$INDICES" => "Index",
        "RDB$INDEX_SEGMENTS" => "Index column",
        "RDB$RELATION_CONSTRAINTS" or "RDB$REF_CONSTRAINTS" or "RDB$CHECK_CONSTRAINTS" => "Constraint",
        "RDB$TRIGGERS" or "RDB$TRIGGER_MESSAGES" => "Trigger",
        "RDB$PROCEDURES" => "Procedure",
        "RDB$PROCEDURE_PARAMETERS" => "Procedure parameter",
        "RDB$FUNCTIONS" => "Function",
        "RDB$FUNCTION_ARGUMENTS" => "Function argument",
        "RDB$PACKAGES" => "Package",
        "RDB$GENERATORS" => "Generator",
        "RDB$EXCEPTIONS" => "Exception",
        "RDB$ROLES" => "Role",
        "RDB$USER_PRIVILEGES" => "Permission",
        "RDB$FILTERS" => "Blob filter",
        "RDB$COLLATIONS" => "Collation",
        "RDB$CHARACTER_SETS" => "Character set",
        "RDB$PUBLICATIONS" or "RDB$PUBLICATION_TABLES" => "Replication",
        _ => table,
    };
}
