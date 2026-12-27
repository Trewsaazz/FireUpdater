namespace FireUpdater.Upgrading;

/// <summary>Finds what will go wrong before it does. Changes nothing.</summary>
internal sealed class Checker(Session session, UpgradeOptions options, Fingerprint source)
{
    private readonly List<Problem> _problems = [];

    public async Task<List<Problem>> Run(CancellationToken cancel)
    {
        if (source.Limbo.Count > 0)
        {
            Add(ProblemKind.Blocks, LimboTitle(source.Limbo), source.Limbo.Select(id => $"transaction {id}").ToList(), LimboAdvice);
            return _problems;
        }
        if (source.ForeignCollations.Count > 0)
        {
            var (title, advice) = ForeignCollations(options.Source.IsServer);
            Add(ProblemKind.Blocks, title, source.ForeignCollations, advice);
            return _problems;
        }
        // The engine cannot read a table whose own name is wrong, and that is no damage.
        var damaged = source.UnreadableTables.Where(table => !source.ImpossibleDates.ContainsKey(table.Key) && !source.UnreadableText.ContainsKey(table.Key)).ToDictionary();
        var forbidden = damaged.Where(table => FirebirdException.IsForbidden(table.Value)).ToDictionary();
        foreach (var table in forbidden.Keys) damaged.Remove(table);
        // See CheckFunctions.
        foreach (var (table, _) in source.UnreadableTables.Where(table => FirebirdException.IsMissingLibrary(table.Value))) damaged.Remove(table);
        if (forbidden.Count > 0) Add(ProblemKind.Blocks, $"{Words.Count(forbidden.Count, "table")} cannot be read with this login", Unreadable(forbidden), FirebirdException.RightsAdvice);
        if (damaged.Count > 0 && source.MalformedNames.Count == 0 && source.TooLongNames.Count == 0)
            Add(ProblemKind.Blocks, UnreadableTitle(damaged.Count), Unreadable(damaged), !session.CanRepair && source.RepairedNames > 0 && damaged.Values.All(reason => reason.Contains("Malformed string", StringComparison.Ordinal))
                    ? "The names of these tables, or of their columns, were stored in another character set, and this server cannot read such tables. Copy the database file from the server and upgrade the file: there FireUpdater corrects the names first."
                    : "All other tables can be read. The file is probably damaged. " + FirebirdException.DamageAdvice);
        if (source.ImpossibleDates.Count > 0)
            Add(ProblemKind.Blocks, $"{Words.Count(source.ImpossibleDates.Count, "table has", "tables have")} dates outside the years 1 to 9999", source.ImpossibleDates.Select(table => $"{table.Key}: {table.Value}").ToList(),
                "Old versions stored such dates. Newer ones refuse to read them, and their gbak does too. Correct or empty them in the original, then run this again. This finds them: "
                + "select * from TABLE where COLUMN < '0001-01-01' or COLUMN > '9999-12-31 23:59:59.9999'");
        if (source.UnreadableText.Count > 0)
            Add(ProblemKind.Blocks, $"{Words.Count(source.UnreadableText.Count, "table has", "tables have")} text that no longer fits its character set, and cannot be read", source.UnreadableText.Select(table => $"{table.Key}: {string.Join(", ", table.Value)}").ToList(),
                "These columns were given another character set while they held text, by a domain or in the system tables. Nothing is damaged. In the original, or in a copy, take the character set away again, then run this again: "
                + "CREATE DOMAIN OLD_TEXT AS VARCHAR(100) CHARACTER SET NONE; and ALTER TABLE T ALTER C TYPE OLD_TEXT; The length is four times that of the column. If it had another character set before, that one does it too. Without a domain, ALTER TABLE keeps the character set as it is.");
        CheckNames();
        CheckData();
        CheckNulls();
        CheckFunctions();
        CheckRoutines();
        if (source.ExternalTables.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(source.ExternalTables.Count, "table keeps its", "tables keep their")} rows in a separate file", source.ExternalTables,
                "The table is upgraded, but its file is not part of the database. Copy the file to the new server and allow its folder in firebird.conf (ExternalFileAccess).");
        if (source.IsEncrypted)
            Add(ProblemKind.Attention, "This database is encrypted, and the new one is not", [],
                "Whoever gets hold of the new file can read it, and the temporary files too while this runs. Encrypt it on the new server, as the maker of the encryption plug-in says, usually with ALTER DATABASE ENCRYPT.");
        if (source.Dialect == 1)
            Add(ProblemKind.Attention, "This is a dialect 1 database", [], "It stays dialect 1, and everything in it keeps its meaning. New programs normally expect dialect 3.");
        // What follows reads the tables again, or takes long, and nothing can be upgraded before this is settled.
        if (source.UnreadableTables.Count > 0) return _problems;
        // The trial needs names it can store, and the keys need names the engine can read.
        if (_problems.Any(problem => problem.Question?.AboutNames == true) || source.TooLongNames.Count > 0) return _problems;
        await CheckCode(cancel);
        // This reads the tables again: not while an answer is still to come, which would do it twice.
        if (_problems.Any(problem => problem.Question is not null) || source.HasIndexWithoutLibrary) return _problems;
        await CheckKeys(cancel);
        await CheckRules(cancel);
        return _problems;
    }

    /// <summary>In a file, only those are left that no adapting helps: Firebird 2.5 and 3.0 for Windows bring an ICU library without languages.</summary>
    public static (string Title, string Advice) ForeignCollations(bool isServer) => isServer
        ? ("The Unicode collations of this database belong to another version of the ICU library",
            "That happens when a database came from another computer. Nothing is damaged, but tables that use them cannot be read. "
            + "Copy the database file from the server and upgrade the file: there FireUpdater adapts its copy. Or, since 3.0, run gfix -icu DATABASE on the server while nobody is connected.")
        : ("This database sorts by the rules of a language, which this version of Firebird can only do on Linux",
            "Nothing is damaged. Its collations were made with LOCALE=, and Firebird 2.5 and 3.0 for Windows know no languages. "
            + "Let FireUpdater read the database through the server it came from: fireupdater upgrade SERVER:DATABASE");

    public static string UnreadableTitle(int tables) => $"{Words.Count(tables, "table has", "tables have")} rows that cannot be read";

    public static List<string> Unreadable(IDictionary<string, string> tables) => tables.Select(table => $"{table.Key}: {table.Value}").ToList();

    public static string LimboTitle(List<long> transactions) => $"{Words.Count(transactions.Count, "transaction was", "transactions were")} prepared, but never finished";

    public const string LimboAdvice = "They changed two databases at once, and the connection broke before the last step. Nobody can read what they wrote until someone decides. "
        + "With the old Firebird, list them with gfix -list DATABASE, then keep a change with gfix -commit NUMBER DATABASE or undo it with gfix -rollback NUMBER DATABASE.";

    private void Add(ProblemKind kind, string title, List<string> items, string advice) => _problems.Add(new Problem(kind, title, items, advice));

    private static string ConnectWith(string charset) => $"Let it connect with {charset}. The setting is called lc_ctype, CharacterSet or charset, depending on the program.";

    private void CheckNames()
    {
        if (source.MalformedNames.Count > 0)
            _problems.Add(new Problem(ProblemKind.NeedsAnswer, $"{Words.Count(source.MalformedNames.Count, "name, comment or piece of code", "names, comments or pieces of code")} {Trouble(source.MalformedNames.Count, options.NameCharset)}",
                source.MalformedNames.Select(text => text.Where).ToList(),
                $"Choose the character set they were typed in: --names-charset, {Hint()}.")
            { Question = new CharsetQuestion(true, SuggestCharset(), source.MalformedNames) });
        else if (source.TooLongNames.Count > 0)
            Add(ProblemKind.Blocks, $"{Words.Count(source.TooLongNames.Count, "name is", "names are")} too long to be corrected", [.. source.TooLongNames],
                "A name can have 31 bytes, and an accented letter takes two once its character set is right. Give these a shorter name in the original, or in a copy of it, then run this again.");
        else if (source.CorrectedNames.Count > 0)
            Add(ProblemKind.Attention, $"Programs that use {(source.CorrectedNames.Count == 1 ? "this name" : "these names")} must connect with a character set now", [.. source.CorrectedNames],
                $"Old Firebird stored accented names without a character set, and only programs that connect without one could use them. In the new database it is the other way round: such a program stops with \"Cannot transliterate character between character sets\". {ConnectWith(options.NameCharset!)}");
        if (source.MalformedNames.Count == 0 && source.TooLongNames.Count == 0 && options.NameCharset is not null && !session.CanRepair && source is { RepairedNames: > 0, NamesAlreadyUtf8: > 0 })
            Add(ProblemKind.Attention, $"Names, comments and code are read as {options.NameCharset}", [],
                $"{(source.NamesAlreadyUtf8 == 1 ? "One of them was" : $"{source.NamesAlreadyUtf8:N0} of them were")} right already and will now be wrong. To repair only the wrong ones, copy the database file from the server and upgrade the file.");
    }

    private void CheckData()
    {
        var samples = source.Tables.SelectMany(table => table.Samples).ToList();
        var fixable = samples.Where(sample => sample.CanBeRepaired).ToList();
        if (fixable.Count > 0)
            _problems.Add(new Problem(ProblemKind.NeedsAnswer, options.DataCharset is null ? "Some Unicode columns hold text in another character set" : options.DataCharset.Contains('=') ? "Some text in tables still needs a character set that can read it" : $"Some text in tables cannot be read as {options.DataCharset}", Columns(fixable),
                $"Choose the character set the text was typed in: --text-charset, {Hint()}.")
            { Question = new CharsetQuestion(false, SuggestCharset(), fixable) });
        if (!session.CanRepair && options.DataCharset?.Contains('=') == true)
            Add(ProblemKind.Blocks, "On a server only one character set can be given for the text in all tables", [], "Copy the database file from the server and upgrade the file: there every column can have its own.");
        foreach (var table in source.Tables)
            foreach (var (column, wrong) in table.RepairedText)
                if (!session.CanRepair && table.CorrectText.TryGetValue(column, out var right))
                    Add(ProblemKind.Blocks, $"{table.Name}.{column} mixes text in {options.DataCharset} with text that is already right", [$"{Words.Count(wrong, "row is", "rows are")} wrong", $"{Words.Count(right, "row is", "rows are")} right"],
                        "On a server the repair converts the whole column and would spoil the right ones. Copy the database file from the server and upgrade the file: there FireUpdater repairs only the wrong ones.");
        var corrected = source.Tables.SelectMany(table => table.RepairedText.Keys.Select(column => $"{table.Name}.{column}")).ToList();
        if (corrected.Count > 0)
            Add(ProblemKind.Attention, $"Programs that use {(corrected.Count == 1 ? "this column" : "these columns")} must connect with a character set now", corrected,
                "The text got there from programs that connect without one. Now that it is right, such a program shows two wrong characters for each accented letter, and stops with \"Malformed string\" when it writes one. "
                + ConnectWith(options.DataCharset!.Contains('=') ? "the one you chose for the text" : options.DataCharset));
        var broken = samples.Where(sample => !sample.CanBeRepaired).ToList();
        if (broken.Count > 0)
            Add(ProblemKind.Blocks, "Some UTF8 columns hold text that is not UTF-8",
                source.Tables.SelectMany(table => table.MalformedText.Where(column => broken.Any(sample => sample.Where == $"{table.Name}.{column.Key}")).SelectMany(column => WithName(table, column))).ToList(),
                "A newer Firebird refuses these rows. " + (options.Source.IsServer ? "Copy the database file from the server and upgrade the file: there FireUpdater can repair them." : "Correct them in the original, then run this again."));

        var split = source.Tables.SelectMany(table => table.SplitLetters.Select(column => $"{table.Name}.{column.Key}: {Words.Count(column.Value, "row")}")).ToList();
        if (source.SplitNames > 0 && !session.CanRepair) split.Add(Words.Count(source.SplitNames, "name, comment or piece of code", "names, comments and pieces of code"));
        if (split.Count > 0)
            Add(options.Source.IsServer ? ProblemKind.Blocks : ProblemKind.Automatic, "Some text has letters such as emoji in an old Unicode column", split,
                "Firebird keeps these in two halves there (UNICODE_FSS), and no version restores that from a backup. " + (options.Source.IsServer
                    ? "Copy the database file from the server and upgrade the file: there FireUpdater can deal with it."
                    : "FireUpdater makes them whole for the restore, and the new Firebird then stores them as they were."));

        var asian = source.Tables.SelectMany(table => table.BrokenAsianText.SelectMany(column => WithName(table, column))).ToList();
        if (asian.Count > 0)
            Add(options.Target.IsAtLeast(Engine.V40) ? ProblemKind.Blocks : ProblemKind.Attention, "Some text is not valid in the character set of its column", asian,
                "Firebird 4.0 and later refuse these rows. Correct them in the original, then run this again.");

        var tooLong = source.Tables.SelectMany(table => table.TooLongText.SelectMany(column => WithName(table, column))).ToList();
        if (source.HasTooLongText(options.Target))
        {
            var lengths = string.Join(", ", source.Tables.SelectMany(table => table.Longest.Select(column => $"{table.Name}.{column.Key} {column.Value:N0}")));
            var isPossible = source.NeededLengths().Values.All(length => length.Bytes <= 32765);
            Add(session.CanRepair && isPossible ? ProblemKind.Automatic : ProblemKind.Blocks, "Some text is longer than its column is declared", tooLong,
                "Before 4.0, Firebird took up to three times as many letters in UNICODE_FSS. Newer versions refuse such a text, or cut it off. Text in a wrong character set can also become too long when it is corrected. " + (!isPossible
                    ? $"A column in UNICODE_FSS can have at most 10,921 letters, one in UTF8 8,191, and these need more: {lengths}. Turn them into a BLOB SUB_TYPE TEXT in the original, or shorten the text, then run this again."
                    : session.CanRepair
                    ? $"In the new database these columns are as long as their longest text: {lengths} letters. A CHAR is filled up with blanks to its new length."
                    : source.IsBefore30
                    ? $"Copy the database file from the server and upgrade the file: there FireUpdater makes these columns as long as their longest text. They need this many letters: {lengths}."
                    : $"Make these columns longer in the original, or shorten the text, then run this again. They need this many letters: {lengths}. For example: ALTER TABLE T ALTER C TYPE VARCHAR(50) CHARACTER SET UNICODE_FSS. "
                        + "A key on such a column has to be dropped first, and made again."));
        }

        var accented = source.Tables.SelectMany(table => table.AccentedAscii.Select(column => $"{table.Name}.{column.Key}: {Words.Count(column.Value, "row")}")).ToList();
        if (accented.Count > 0)
            Add(session.CanRepair ? ProblemKind.Automatic : source.IsBefore30 ? ProblemKind.Blocks : ProblemKind.Attention, $"{Words.Count(accented.Count, "column in ASCII holds", "columns in ASCII hold")} accented letters", accented,
                "Firebird 3.0 and later refuse such letters in ASCII. " + (session.CanRepair
                    ? "In the new database, the columns that are in ASCII have no character set (NONE). Every byte stays, and programs read and write them as before. "
                        + "Procedures and triggers that keep such a text in a variable or parameter in ASCII will refuse it: declare those with CHARACTER SET NONE."
                    : source.IsBefore30 ? "Copy the database file from the server and upgrade the file: there FireUpdater can deal with it." : "They stay as they are, and nothing changes: they can be read, but not stored again."));

        var undeclared = source.Tables.SelectMany(table => table.UndeclaredText.Select(column => $"{table.Name}.{column.Key}: {Words.Count(column.Value, "row")}")).ToList();
        if (undeclared.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(undeclared.Count, "column holds", "columns hold")} accented letters without saying in which character set", undeclared,
                "They arrive byte for byte the same, and programs that connect as before read them as before. A program that connects with UTF8 shows them wrong or gets an error, as it would today.");

        List<string> Columns(List<MalformedText> of) => of.Select(sample => sample.Where).Distinct()
            .Select(where => $"{where}: {Words.Count(source.Tables.Sum(table => table.MalformedText.Where(count => $"{table.Name}.{count.Key}" == where).Sum(count => count.Value)), "row")}").ToList();
    }

    /// <summary>The database's own character set is the best guess for what its owners typed.</summary>
    private string SuggestCharset() => TextRepair.ForCharset(source.Charset) is null ? "WIN1252" : source.Charset;

    private static string Trouble(int count, string? triedCharset) =>
        triedCharset is not null ? $"cannot be read as {triedCharset}" : $"{(count == 1 ? "was" : "were")} stored without a character set";

    private string Hint() => TextRepair.ForCharset(source.Charset) is null ? "for example WIN1252 for Western European Windows" : $"most likely {source.Charset}, which the database itself uses";

    private void CheckNulls()
    {
        foreach (var table in source.Tables)
            foreach (var (column, count) in table.ForbiddenNulls)
                Add(ProblemKind.Blocks, $"{table.Name}.{column} must not be empty, but {Words.Count(count, "row has", "rows have")} no value", Rows(table, column, count),
                    $"Give these rows a value in the original, then run this again: UPDATE {table.Name} SET {column} = ... WHERE {column} IS NULL");
    }

    /// <summary>The first rows by their primary key, and how many there are.</summary>
    private static List<string> Rows(TableFingerprint table, string column, long count)
    {
        var rows = table.WrongRows.GetValueOrDefault(column, []).ToList();
        if (rows.Count < count) rows.Add($"{Words.Count(count, "row")} in total");
        return rows;
    }

    private static IEnumerable<string> WithName(TableFingerprint table, KeyValuePair<string, long> column) =>
        Rows(table, column.Key, column.Value).Select(row => $"{table.Name}.{column.Key}: {row}");

    private async Task CheckKeys(CancellationToken cancel)
    {
        const string index = "RDB$INDICES ";
        var switchedOff = source.Objects.Where(row => row.Key.StartsWith(index, StringComparison.Ordinal) && row.Value.GetValueOrDefault("RDB$INDEX_INACTIVE", "0") != "0").Select(row => row.Key[index.Length..]).ToList();
        var broken = await session.Source<List<BrokenKey>>(WorkerTask.BrokenKeys, cancel, request => request with { NameCharset = options.NameCharset, OnlyWrongText = session.CanRepair, Threads = Session.Readers, Lines = switchedOff });
        foreach (var key in broken)
        {
            var columns = string.Join(", ", key.Columns);
            if (key.Parent is null)
                Add(ProblemKind.Blocks, $"{key.Table} has several rows with the same {columns}, which must be unique", key.Values,
                    (source.Tables.Any(table => table.Name == key.Table && key.Columns.Any(table.RepairedText.ContainsKey)) ? "They are only the same now that the character set is right. " : "The old Firebird let them in, usually through a damaged index. ") + "Correct or remove these rows in the original, then run this again.");
            else
                Add(ProblemKind.Blocks, $"{key.Table} has rows whose {columns} does not exist in {key.Parent}", key.Values,
                    $"A foreign key forbids this. In the original, add what is missing to {key.Parent}, or correct these rows, then run this again.");
        }
    }

    private async Task CheckRules(CancellationToken cancel)
    {
        var rules = await session.Source<List<BrokenRule>>(WorkerTask.BrokenRules, cancel, request => request with { NameCharset = options.NameCharset, OnlyWrongText = session.CanRepair, Threads = Session.Readers });
        foreach (var rule in rules.Where(rule => rule.Reason is null))
            Add(ProblemKind.Attention, $"{rule.Table} has rows that break the rule {rule.Rule}", rule.Rows,
                "They were probably there before the rule. They arrive unchanged, but neither the old nor the new version lets anyone change such a row without correcting it.");
        var unknown = rules.Where(rule => rule.Reason is not null).ToList();
        if (unknown.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(unknown.Count, "rule")} could not be tried on the rows", unknown.Select(rule => $"{rule.Table}, {rule.Rule}: {rule.Reason}").ToList(),
                "Usually because of a library function that is not here, or a name that became a reserved word. Nothing is wrong with the rows as far as is known, and they arrive unchanged.");
    }

    /// <summary>Code in libraries that is not declared the old way: external routines since 3.0, and blob filters.</summary>
    private void CheckRoutines()
    {
        var items = new List<string>();
        foreach (var (key, row) in source.Objects)
        {
            var space = key.IndexOf(' ');
            var what = $"{ObjectReader.Describe(key[..space]).ToLowerInvariant()} {key[(space + 1)..].Replace(ObjectReader.Separator, '.')}";
            var entry = row.GetValueOrDefault("RDB$ENTRYPOINT", "");
            if (row.TryGetValue("RDB$ENGINE_NAME", out var engine) && !entry.StartsWith(ObjectReader.PluginOfFirebird, StringComparison.Ordinal)) items.Add($"{what} ({engine}: {entry})");
            else if (key.StartsWith("RDB$FILTERS ", StringComparison.Ordinal)) items.Add($"{what} ({row.GetValueOrDefault("RDB$MODULE_NAME")})");
        }
        if (items.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(items.Count, "routine runs", "routines run")} code from outside the database", items,
                $"What uses them fails until their plug-in or library for {options.Target} is installed on the new server.");
    }

    private void CheckFunctions()
    {
        var dropsUdfs = options.Target.IsAtLeast(Engine.V40);
        var standard = source.Functions.Where(LegacyFunctions.IsStandard).ToList();
        var replaced = dropsUdfs ? standard.Where(function => LegacyFunctions.CanReplace(function, options.Target)).ToList() : [];
        var emptied = replaced.Where(LegacyFunctions.GivesNullForNull).Select(function => function.Name).ToList();
        if (replaced.Count > 0)
            Add(ProblemKind.Automatic, $"{Words.Count(replaced.Count, "function comes", "functions come")} from the old ib_udf and fbudf libraries", replaced.Select(Describe).ToList(),
                $"{options.Target} no longer has these libraries. Functions with the same names, written in SQL, replace them and give the same answers. "
                + (emptied.Count == 0 ? "" : $"Only for NULL, {string.Join(", ", emptied)} {(emptied.Count == 1 ? "gives" : "give")} NULL now, where the old library calculated with 0: look for code that relies on it. ")
                + "Impossible calculations, such as MOD(X, 0) or LN(0), give an error, where the libraries of some old versions gave infinity. Stored data is not affected.");

        if (session.Emptied.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(session.Emptied.Count, "column is", "columns are")} empty in the new database, as you asked", session.Emptied,
                "Their formula needs a library that is not here. What uses these columns gets NULL. Once a 64-bit version of the library is installed on the new server and allowed in its firebird.conf (UdfAccess), these commands bring the formulas back.");
        var left = LegacyFunctions.WithoutReplacement(source.Functions, options.Target);
        List<string> columns = [.. left.SelectMany(function => function.UsedBy.Where(user => user.StartsWith(ObjectReader.InColumn, StringComparison.Ordinal))
            .Select(user => $"{user[ObjectReader.InColumn.Length..]} calls {function.Name} ({function.Module})")).Concat(source.PluginColumns).Order(StringComparer.Ordinal)];
        // Whatever else keeps Firebird from finding one.
        columns.AddRange(source.UnreadableTables.Where(table => FirebirdException.IsMissingLibrary(table.Value) && !columns.Any(column => column.StartsWith(table.Key + '.', StringComparison.Ordinal))).Select(table => $"{table.Key}: {table.Value}"));
        // An answer about the names comes first.
        var canEmpty = session.CanRepair && !options.EmptyLibraryColumns;
        if (columns.Count > 0 && !(options.EmptyLibraryColumns && session.CanRepair && source.MalformedNames.Count > 0))
            _problems.Add(new Problem(ProblemKind.Blocks, $"{Words.Count(columns.Count, "column is", "columns are")} calculated with a library that is not here", columns,
                "Firebird does not open such a table without the library, so its rows cannot be compared. Nothing is damaged. "
                + (canEmpty ? "Run this again with --empty-library-columns: these columns are empty in the new database, everything else is compared, and the report has the commands that bring the formulas back. Or remove them first, on the old server: ALTER TABLE T DROP N"
                    : "On the old server, in the original or in a copy, remove these columns (ALTER TABLE T DROP N), and run this again. Add them to the new database when a 64-bit version of the library is installed on its server.")) { CanEmptyColumns = canEmpty });
        if (left.Count == 0) return;
        var used = left.Where(function => function.UsedBy.Count > 0).ToList();
        var inIndexes = used.Where(function => function.IsInIndex).ToList();
        if (inIndexes.Count > 0)
            Add(ProblemKind.Blocks, "An index is calculated with a function from an external library", inIndexes.Select(Describe).ToList(),
                "The index cannot be built without the library. Drop the index in the original, run this again, and create it afterwards.");
        var others = left.Except(inIndexes).ToList();
        if (others.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(others.Count, "function comes", "functions come")} from {(dropsUdfs ? "an external library that has no replacement" : "an external library")}", others.Select(Describe).ToList(),
                "Their code is outside the database. What uses them fails until a 64-bit version of the library is installed on the new server and allowed in firebird.conf (UdfAccess), or the functions are rewritten.");
    }

    private static string Describe(ExternalFunction function) =>
        $"{function.Name} ({function.Module}){(function.UsedBy.Count == 0 ? ", not used" : $", used by {string.Join(", ", function.UsedBy)}")}";

    /// <summary>Upgrades an empty copy, and compiles all the code in it with the new version.</summary>
    private async Task CheckCode(CancellationToken cancel)
    {
        var converted = await session.Convert(source, session.Work.File("trial.fdb"), structureOnly: true, cancel);
        if (!converted.Created)
        {
            Add(ProblemKind.Blocks, $"{options.Target} refuses the structure of this database", converted.Messages, options.NameCharset is not null && options.Source.IsServer
                ? "Copy the database file from the server and upgrade the file: FireUpdater can repair more there."
                : "Fix what the messages name in the original, then run this again.");
            return;
        }
        var trial = session.Target(session.Work.File("trial.fdb"), local: true);
        await session.ReplaceFunctions(trial, source, cancel);
        if (session.StillCalled.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(session.StillCalled.Count, "old library function is", "old library functions are")} called by code that FireUpdater could not adapt", session.StillCalled.Select(Describe).ToList(),
                "This code fails until it is edited and saved again with the new version: the name then means the built-in function.");

        var compiled = await session.Run<CompileResult>(trial with { Task = WorkerTask.Compile }, cancel);
        // Code that calls an external function cannot be judged here, where the library is missing. That was reported above.
        var unavailable = LegacyFunctions.WithoutReplacement(source.Functions, options.Target).SelectMany(function => function.UsedBy).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var errors = compiled.Errors.Where(error => !unavailable.Contains(error.Item)).ToList();
        if (errors.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(errors.Count, "piece of code", "pieces of code")} will run, but cannot be edited until corrected",
                errors.Select(error => $"{error.Item}: {error.Message.ReplaceLineEndings(" ")}").ToList(),
                $"{options.Target} no longer accepts how they are written, often because a name became a reserved word. Put the name in double quotes, or change it, the next time you edit them."
                + (errors.Any(error => error.Message.Contains("conversion error from string", StringComparison.Ordinal)) ? " DATE 'TODAY' and TIMESTAMP 'NOW' are now CURRENT_DATE and CURRENT_TIMESTAMP." : ""));

        if (compiled.TimeText.Count > 0 && options.Target.IsAtLeast(Engine.V40) && !session.SourceEngine.IsAtLeast(Engine.V40))
            Add(ProblemKind.Attention, $"{Words.Count(compiled.TimeText.Count, "piece of code makes", "pieces of code make")} text out of the current time", compiled.TimeText,
                $"In {options.Target} this text ends with the time zone, such as \"Europe/Madrid\", and may no longer fit where it goes. Write LOCALTIMESTAMP instead of CURRENT_TIMESTAMP, and LOCALTIME instead of CURRENT_TIME.");

        // A server restores the new database with its own library.
        if ((source.AdaptedCollations > 0 || source.EngineVersion.StartsWith("LI-", StringComparison.Ordinal)) && options.Output is not { IsServer: true })
            Add(ProblemKind.Attention, "This database comes from Linux, or from another computer with an ICU library of its own", [],
                "If the new server is such a computer too, and says that a collation is not installed, run this there once, while nobody is connected: gfix -icu DATABASE");

        if (compiled.Hidden.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(compiled.Hidden.Count, "piece of code has", "pieces of code have")} no source", compiled.Hidden,
                "Their maker removed it. They keep running as they are, but nobody can edit them, and FireUpdater cannot tell whether the new version would still accept them.");

        var names = PlainNames();
        var before = await session.Source<List<string>>(WorkerTask.ReservedNames, cancel, request => request with { Lines = names });
        var after = await session.Run<List<string>>(trial with { Task = WorkerTask.ReservedNames, Lines = names }, cancel);
        var reserved = after.Except(before).ToHashSet(StringComparer.Ordinal);
        if (reserved.Count > 0)
            Add(ProblemKind.Attention, $"{Words.Count(reserved.Count, "name is", "names are")} now a reserved word", WhereUsed(reserved),
                source.Dialect == 1
                    ? "Programs can no longer use these names in SQL, because dialect 1 has no quoted names. Rename them in the original first, or convert the database to dialect 3."
                    : "Programs that use these names in SQL must now write them in double quotes, for example \"OFFSET\".");
    }

    private static readonly string[] NamedTables = ["RDB$RELATIONS", "RDB$RELATION_FIELDS", "RDB$PROCEDURES", "RDB$FUNCTIONS", "RDB$GENERATORS"];

    private IEnumerable<(string Name, string Where)> Names() =>
        from row in source.Objects
        let space = row.Key.IndexOf(' ')
        let table = row.Key[..space]
        where NamedTables.Contains(table)
        let path = row.Key[(space + 1)..]
        select (path.Split(ObjectReader.Separator)[^1], $"{ObjectReader.Describe(table).ToLowerInvariant()} {path.Replace(ObjectReader.Separator, '.')}");

    /// <summary>Names that could be written without quotes; the others were always quoted.</summary>
    private List<string> PlainNames() => Names().Select(item => item.Name).Distinct()
        .Where(name => name.Length > 0 && char.IsAsciiLetterUpper(name[0]) && name.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c is '_' or '$')).ToList();

    private List<string> WhereUsed(HashSet<string> reserved) => Names().Where(item => reserved.Contains(item.Name)).Select(item => item.Where).ToList();
}
