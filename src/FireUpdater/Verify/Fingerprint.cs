namespace FireUpdater.Verify;

/// <summary>Everything about a database that an upgrade must keep, small enough to compare.</summary>
internal sealed class Fingerprint
{
    public string EngineVersion { get; set; } = "";
    public int Dialect { get; set; }
    public int PageSize { get; set; }
    public string Charset { get; set; } = "NONE";
    public string Owner { get; set; } = "";
    public bool ForcedWrites { get; set; }
    public long SweepInterval { get; set; }

    /// <summary>Second copies that the engine kept up to date. A restore does not make them again.</summary>
    public int Shadows { get; set; }

    public List<TableFingerprint> Tables { get; set; } = [];

    /// <summary>Computed columns: calculated by the engine, not stored, so they are compared apart.</summary>
    public List<TableFingerprint> Computed { get; set; } = [];

    /// <summary>What each view shows. Stored nowhere either, and only read when asked for.</summary>
    public List<TableFingerprint> Views { get; set; } = [];

    public SortedDictionary<string, string> Generators { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The counters behind identity columns, by "TABLE.COLUMN".</summary>
    public SortedDictionary<string, string> Identities { get; set; } = new(StringComparer.Ordinal);

    /// <summary>What people were allowed on system tables, without what every database allows. No restore keeps it.</summary>
    public SortedSet<string> SystemPermissions { get; set; } = new(StringComparer.Ordinal);

    /// <summary>How much each domain has to allow for the text that is there. A column without a domain has one of its own in RDB$FIELDS.</summary>
    public Dictionary<string, (int Letters, int Bytes)> NeededLengths() =>
        Tables.Concat(Computed).Concat(Views).SelectMany(table => table.Longest.Select(column => (Domain: Objects.GetValueOrDefault($"RDB$RELATION_FIELDS {table.Name}{ObjectReader.Separator}{column.Key}")?.GetValueOrDefault("RDB$FIELD_SOURCE"), Letters: column.Value)))
            .Where(column => column.Domain is not null).GroupBy(column => column.Domain!, column => column.Letters)
            .ToDictionary(domain => domain.Key, domain => (domain.Max(), domain.Max() * (Objects.GetValueOrDefault($"RDB$FIELDS {domain.Key}")?.GetValueOrDefault("RDB$CHARACTER_SET_ID") == "4" ? 4 : 3)));

    /// <summary>The bytes of the longest index key that a column which has to be longer is in.</summary>
    public int LongestWidenedKey()
    {
        var needed = NeededLengths();
        var segments = Objects.Keys.Where(key => key.StartsWith("RDB$INDEX_SEGMENTS ", StringComparison.Ordinal)).Select(key => key["RDB$INDEX_SEGMENTS ".Length..].Split(ObjectReader.Separator)).ToLookup(key => key[0], key => key[1]);
        var longest = 0;
        foreach (var (key, index) in Objects.Where(row => row.Key.StartsWith("RDB$INDICES ", StringComparison.Ordinal)))
        {
            var columns = segments[key["RDB$INDICES ".Length..]].ToList();
            var table = $"RDB$RELATION_FIELDS {index["RDB$RELATION_NAME"]}{ObjectReader.Separator}";
            // An index on an expression has no columns, and may use any of its table.
            if (columns.Count == 0) columns = Objects.Keys.Where(row => row.StartsWith(table, StringComparison.Ordinal)).Select(row => row[table.Length..]).Where(column => needed.ContainsKey(Objects[table + column]["RDB$FIELD_SOURCE"])).ToList();
            var domains = columns.Select(column => Objects[table + column]["RDB$FIELD_SOURCE"]).ToList();
            if (!domains.Any(needed.ContainsKey)) continue;
            var length = domains.Sum(domain => needed.TryGetValue(domain, out var widened) ? widened.Bytes : int.Parse(Objects[$"RDB$FIELDS {domain}"]["RDB$FIELD_LENGTH"]));
            // Measured: Firebird keeps a few bytes for itself, and in a key of several columns every fifth.
            longest = Math.Max(longest, 16 + (domains.Count == 1 ? length : length * 5 / 4 + 5 * domains.Count));
        }
        return longest;
    }

    /// <summary>3.0 still counts the bytes, so there only text that was corrected can need more than its column has.</summary>
    public bool HasTooLongText(Engine target) =>
        Tables.Any(table => table.TooLongText.Count > 0 && (target.IsAtLeast(Engine.V40) || table.TooLongText.Keys.Any(table.RepairedText.ContainsKey)));

    public bool IsBefore30 => EngineVersion.Contains("V2.", StringComparison.Ordinal);

    /// <summary>System table rows: "TABLE key" to column to value. Long values are hashed.</summary>
    public SortedDictionary<string, SortedDictionary<string, string>> Objects { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The system table columns that exist here, because versions differ and only common ones compare.</summary>
    public SortedSet<string> ObjectColumns { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Those among them that hold numbers, where versions differ in whether they write 0 or nothing.</summary>
    public SortedSet<string> NumberColumns { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Those among them that hold compiled code.</summary>
    public SortedSet<string> CodeColumns { get; set; } = new(StringComparer.Ordinal);

    public List<MalformedText> MalformedNames { get; set; } = [];

    /// <summary>Names that no longer fit in the system tables once they are corrected.</summary>
    public SortedSet<string> TooLongNames { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Transactions that were prepared and never finished. Nothing else was read when there are any.</summary>
    public List<long> Limbo { get; set; } = [];

    /// <summary>Tables with rows that cannot be read, with the reason. They are not among <see cref="Tables"/>.</summary>
    public SortedDictionary<string, string> UnreadableTables { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Those among them that are not damaged, but hold dates no calendar has: the columns, with the number of rows.</summary>
    public SortedDictionary<string, string> ImpossibleDates { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Columns, by table, that were given another character set while they held text that is not valid in it. No version reads them.</summary>
    public SortedDictionary<string, SortedSet<string>> UnreadableText { get; set; } = new(StringComparer.Ordinal);

    /// <summary>True when the rows could not be read, because of malformed names or transactions in limbo.</summary>
    public bool RowsAreMissing { get; set; }

    /// <summary>Unicode collations of another version of the ICU library than the one here. Nothing that uses them can be read.</summary>
    public List<string> ForeignCollations { get; set; } = [];

    /// <summary>How many of them were adapted in the working copy.</summary>
    public int AdaptedCollations { get; set; }

    /// <summary>How many names, comments and pieces of code were read in the given character set because they were wrong.</summary>
    public int RepairedNames { get; set; }

    /// <summary>The names among them, as they are now.</summary>
    public SortedSet<string> CorrectedNames { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The same for those with letters such as emoji in two halves, which need no character set.</summary>
    public int SplitNames { get; set; }

    /// <summary>Names and code outside ASCII that are valid UTF-8, which a character set repair would damage.</summary>
    public int NamesAlreadyUtf8 { get; set; }

    public long SizeInBytes { get; set; }

    /// <summary>Only on a server, which has the plug-in and the key.</summary>
    public bool IsEncrypted { get; set; }
    public List<string> ExternalTables { get; set; } = [];

    /// <summary>Functions from external libraries.</summary>
    public List<ExternalFunction> Functions { get; set; } = [];

    /// <summary>Computed columns of tables that call a routine of a plug-in, such as "T.N calls F (UDR: module!f)".</summary>
    public List<string> PluginColumns { get; set; } = [];

    /// <summary>
    /// An index is calculated with a library that is not here. Firebird then refuses every query for which it looks at the
    /// indexes of that table, and 2.5 and 3.0 take a minute for each. Reading it from start to end works all the same.
    /// </summary>
    public bool HasIndexWithoutLibrary => Functions.Any(function => function.IsInIndex
        && !(LegacyFunctions.IsStandard(function) && (IsBefore30 || EngineVersion.Contains("V3.", StringComparison.Ordinal))));
}

internal sealed class TableFingerprint
{
    public string Name { get; set; } = "";
    public long Rows { get; set; }

    /// <summary>The sum of the SHA-256 of every row, so it does not depend on the order rows come in.</summary>
    public string Hash { get; set; } = "";

    /// <summary>Per column, and only when asked for: finds which column differs.</summary>
    public Dictionary<string, string>? ColumnHashes { get; set; }

    /// <summary>NOT NULL columns that hold NULLs, with the number of rows.</summary>
    public Dictionary<string, long> ForbiddenNulls { get; set; } = [];

    /// <summary>UTF-8 columns that hold something else, with the number of rows.</summary>
    public Dictionary<string, long> MalformedText { get; set; } = [];

    /// <summary>The same for columns in an old Asian character set.</summary>
    public Dictionary<string, long> BrokenAsianText { get; set; } = [];

    /// <summary>Columns that hold more than ASCII, but do not say in which character set.</summary>
    public Dictionary<string, long> UndeclaredText { get; set; } = [];

    /// <summary>
    /// Columns in ASCII that hold more than that. Firebird 2.5 and older store any byte there. Since 3.0 a CHAR with such a
    /// letter cannot be read, a blob cannot be restored, and nothing like it can be stored again. See <see cref="Workers.ColumnRepair"/>.
    /// </summary>
    public Dictionary<string, long> AccentedAscii { get; set; } = [];

    /// <summary>
    /// Columns in Unicode that hold more letters than they are declared for. Every version before 4.0 only counted the bytes
    /// in UNICODE_FSS, three for each letter. 4.0 refuses such a text, and cuts it off in a CHAR. Repaired text needs more
    /// bytes than before, so then every version refuses it.
    /// </summary>
    public Dictionary<string, long> TooLongText { get; set; } = [];

    /// <summary>The number of letters in the longest text of those columns.</summary>
    public Dictionary<string, int> Longest { get; set; } = [];

    /// <summary>The primary keys of the first rows with something wrong, by column.</summary>
    public Dictionary<string, List<string>> WrongRows { get; set; } = [];

    /// <summary>With a character set to repair text in tables: values that were wrong, and that were right already.</summary>
    public Dictionary<string, long> RepairedText { get; set; } = [];
    public Dictionary<string, long> CorrectText { get; set; } = [];

    /// <summary>Values with letters such as emoji that Firebird keeps as two halves. See <see cref="Workers.SplitLetters"/>.</summary>
    public Dictionary<string, long> SplitLetters { get; set; } = [];

    /// <summary>A few malformed values, for a preview.</summary>
    public List<MalformedText> Samples { get; set; } = [];

    public string? Error { get; set; }

    /// <summary>Takes in what another reader found in other rows of the same table.</summary>
    public void Add(TableFingerprint other)
    {
        Error ??= other.Error;
        if (Error is not null) return;
        Rows += other.Rows;
        Hash = RowSum.Add(Hash, other.Hash);
        foreach (var (column, hash) in other.ColumnHashes ?? []) ColumnHashes![column] = RowSum.Add(ColumnHashes[column], hash);
        foreach (var (mine, others) in new[] { (ForbiddenNulls, other.ForbiddenNulls), (MalformedText, other.MalformedText), (BrokenAsianText, other.BrokenAsianText), (TooLongText, other.TooLongText),
            (UndeclaredText, other.UndeclaredText), (AccentedAscii, other.AccentedAscii), (RepairedText, other.RepairedText), (CorrectText, other.CorrectText), (SplitLetters, other.SplitLetters) })
            foreach (var (column, count) in others) mine[column] = mine.GetValueOrDefault(column) + count;
        foreach (var (column, letters) in other.Longest) Longest[column] = Math.Max(letters, Longest.GetValueOrDefault(column));
        foreach (var (column, rows) in other.WrongRows) WrongRows[column] = [.. WrongRows.GetValueOrDefault(column, []).Concat(rows).Take(MostWrongRows)];
        Samples = [.. Samples.Concat(other.Samples).GroupBy(sample => sample.Where).SelectMany(column => column.Take(MostSamples))];
    }

    /// <summary>Of each column.</summary>
    public const int MostWrongRows = 20, MostSamples = 5;
}

/// <summary>Text that is not valid in the character set it is stored as.</summary>
internal sealed record MalformedText(string Where, byte[] Bytes, bool CanBeRepaired = true);

internal sealed record ExternalFunction(string Name, string Module, string EntryPoint, List<string> UsedBy)
{
    /// <summary>By position. Position 0 is the returned value, unless a parameter is returned.</summary>
    public List<FunctionArgument> Arguments { get; init; } = [];

    public int ReturnPosition { get; init; }

    public bool IsInIndex => UsedBy.Any(user => user.StartsWith("index ", StringComparison.Ordinal));
}

/// <param name="Type">Firebird's number for the type, as in RDB$FIELD_TYPE.</param>
/// <param name="Mechanism">How it is passed, as in RDB$MECHANISM.</param>
internal sealed record FunctionArgument(int Position, int Type, int Length, int Scale, string? Charset, int BytesPerCharacter, int Mechanism = 1)
{
    /// <summary>Declared with NULL. Without that word a library is given 0 or an empty text in its place.</summary>
    public bool KeepsNull => Mechanism == 5;

    /// <summary>BY DESCRIPTOR: a library is given the value as it is, in its own type and length, and sees whether it is NULL.</summary>
    public bool IsDescribed => Mechanism is 2 or 3;
}
