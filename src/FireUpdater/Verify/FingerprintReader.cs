using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FireUpdater.Firebird;

namespace FireUpdater.Verify;

/// <summary>Reads a whole database into a <see cref="Fingerprint"/>. Runs inside a worker process.</summary>
internal sealed partial class FingerprintReader(WorkerRequest request, Action<string, long> progress)
{
    private readonly Encoding? _nameEncoding = request.NameCharset is { } name ? TextRepair.ForCharset(name) : null;
    private readonly TextCharsets? _textCharsets = TextCharsets.Parse(request.DataCharset);
    private readonly Fingerprint _result = new();
    private long _rows;

    private Database Open() => new(request.Database, request.User, request.Password);

    public Fingerprint Read()
    {
        using var database = Open();
        _result.EngineVersion = database.EngineVersion();
        _result.Dialect = (int)database.Info(62);
        _result.PageSize = (int)database.Info(14);
        _result.SizeInBytes = _result.PageSize * database.Info(21);
        _result.ForcedWrites = database.Info(52) != 0;
        _result.IsEncrypted = database.Info(134) != 0; // or on the way there; 2.x does not know the question
        _result.SweepInterval = database.Info(31);
        _result.Limbo = database.LimboTransactions();
        if (_result.Limbo.Count > 0)
        {
            // Nobody can read what such a transaction wrote, in tables or in the structure.
            _result.RowsAreMissing = true;
            return _result;
        }
        _result.Shadows = int.Parse(database.Scalar("select count(distinct rdb$shadow_number) from rdb$files where rdb$shadow_number > 0")!);
        _result.Charset = database.Scalar("select rdb$character_set_name from rdb$database") ?? "NONE";
        _result.Owner = database.Scalar("select rdb$owner_name from rdb$relations where rdb$relation_name = 'RDB$DATABASE'") ?? "";

        progress("the structure", 0);
        new ObjectReader(database, _nameEncoding, request.OnlyWrongText, _result).Read();

        _result.ForeignCollations = ReadForeignCollations(database);
        if (_result.ForeignCollations.Count > 0)
        {
            _result.RowsAreMissing = true;
            return _result;
        }

        var tables = ReadTables(database, views: false);
        if (_textCharsets?.Names.FirstOrDefault(name => !tables.Any(table => name.Equals(table.Name, StringComparison.OrdinalIgnoreCase)
            || table.Fields.Any(field => name.Equals($"{table.Name}.{field.Name}", StringComparison.OrdinalIgnoreCase)))) is { } unknown)
            throw new UserException($"There is no table or column {unknown}, for which a character set was given.", "Write it as TABLE.COLUMN=CHARSET, for example WIN1252;LOG.NOTE=DOS850.");
        if (request.OnlyTables is { } only) tables = tables.Where(table => only.Contains(table.Name)).ToList();
        if (!request.StructureOnly) ReadData(database, tables, request.Views ? ReadComparableViews(database) : []);
        return _result;
    }

    private List<string> ReadForeignCollations(Database database)
    {
        var collations = new List<(string Name, string Charset)>();
        using (var rows = database.Query("select c.rdb$collation_name, s.rdb$character_set_name from rdb$collations c join rdb$character_sets s on s.rdb$character_set_id = c.rdb$character_set_id where c.rdb$specific_attributes containing 'COLL-VERSION='"))
            while (rows.Read()) collations.Add((rows.RawName(0), rows.RawName(1)));
        return collations.Where(IsForeign).Select(collation => Display(collation.Name)).ToList();

        bool IsForeign((string Name, string Charset) collation)
        {
            try { database.Scalar($"select count(*) from rdb$database where cast('a' as varchar(1) character set {collation.Charset}) collate {Sql.Quote(collation.Name)} = 'a'"); }
            catch (FirebirdException error) when (error.Message.Contains("is not installed", StringComparison.Ordinal)) { return true; }
            return false;
        }
    }

    /// <param name="Raw">The name's stored bytes as Latin-1 characters, which is how it goes back into SQL.</param>
    private sealed record Field(string Raw, string Name, bool Computed, bool NotNull, int Charset, bool IsText, bool IsArray, bool IsChar, bool IsBlob, string? DateType, string Select, int Letters);

    private sealed record Table(string Raw, string Name, List<Field> Fields, List<string> PrimaryKey)
    {
        /// <summary>Which rows to read, as an SQL condition, when several readers share the table.</summary>
        public string Share { get; init; } = "";
    }

    private string Display(string raw) => Display(raw, _nameEncoding, request.OnlyWrongText);

    internal static string Display(string raw, Encoding? encoding, bool onlyWrong)
    {
        var bytes = Encoding.Latin1.GetBytes(raw);
        return encoding is not null && !(onlyWrong && TextRepair.IsValidUtf8(bytes)) && TextRepair.JoinHalves(bytes) is null ? encoding.GetString(bytes) : TextRepair.Lenient(bytes);
    }

    /// <summary>Without those on system tables, which differ between versions, and those that never show the same twice.</summary>
    private List<Table> ReadComparableViews(Database database)
    {
        var others = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = database.Query("select rdb$view_name from rdb$view_relations where rdb$relation_name starting with 'RDB$' and rdb$relation_name <> 'RDB$DATABASE' or rdb$relation_name starting with 'MON$' or rdb$relation_name starting with 'SEC$'"))
            while (rows.Read()) others.Add(rows.RawName(0));
        using (var rows = database.Query("select rdb$relation_name, rdb$view_source from rdb$relations where rdb$view_source is not null"))
            while (rows.Read())
                if (Changing().IsMatch(Encoding.Latin1.GetString(database.ReadBlob(rows.BlobId(1))))) others.Add(rows.RawName(0));
        return ReadTables(database, views: true).Where(view => !others.Contains(view.Raw)).ToList();
    }

    [GeneratedRegex(@"\b(CURRENT_TIME|CURRENT_TIMESTAMP|CURRENT_CONNECTION|CURRENT_TRANSACTION|LOCALTIME|LOCALTIMESTAMP|RAND|GEN_UUID)\b|'NOW'", RegexOptions.IgnoreCase)]
    private static partial Regex Changing();

    private List<Table> ReadTables(Database database, bool views)
    {
        var hasTypes = database.Scalar("select count(*) from rdb$relation_fields where rdb$relation_name = 'RDB$RELATIONS' and rdb$field_name = 'RDB$RELATION_TYPE'") != "0";
        var tables = new Dictionary<string, Table>(StringComparer.Ordinal);
        using var rows = database.Query($"""
            select r.rdb$relation_name, rf.rdb$field_name,
                case when f.rdb$computed_blr is null then 0 else 1 end,
                case when coalesce(rf.rdb$null_flag, 0) = 1 or coalesce(f.rdb$null_flag, 0) = 1 then 1 else 0 end,
                coalesce(f.rdb$character_set_id, 0), f.rdb$field_type, coalesce(f.rdb$field_sub_type, 0), coalesce(f.rdb$dimensions, 0),
                case when r.rdb$external_file is null then 0 else 1 end,
                {(hasTypes ? "coalesce(r.rdb$relation_type, 0)" : "0")}, r.rdb$external_file, f.rdb$field_length, coalesce(f.rdb$character_length, 0)
            from rdb$relations r
            join rdb$relation_fields rf on rf.rdb$relation_name = r.rdb$relation_name
            join rdb$fields f on f.rdb$field_name = rf.rdb$field_source
            where coalesce(r.rdb$system_flag, 0) = 0 and r.rdb$view_blr is {(views ? "not null" : "null")}
            order by r.rdb$relation_name, rf.rdb$field_name
            """);
        while (rows.Read())
        {
            var raw = rows.RawName(0);
            if (rows.Number(8) == 1)
            {
                var external = $"{Display(raw)}: {rows.Text(10)}";
                if (!_result.ExternalTables.Contains(external)) _result.ExternalTables.Add(external);
                continue;
            }
            if (rows.Number(9) is 4 or 5) continue; // a global temporary table never has rows for a new connection
            if (!tables.TryGetValue(raw, out var table)) tables[raw] = table = new Table(raw, Display(raw), [], []);
            var isText = rows.Number(5) is 14 or 37 || (rows.Number(5) == 261 && rows.Number(6) == 1);
            table.Fields.Add(new Field(rows.RawName(1), Display(rows.RawName(1)), rows.Number(2) == 1, rows.Number(3) == 1, (int)rows.Number(4), isText, rows.Number(7) > 0, rows.Number(5) == 14, rows.Number(5) == 261,
                rows.Number(5) switch { 12 => "date", 35 => "timestamp", _ => null },
                rows.Number(7) > 0 ? Sql.Quote(rows.RawName(1)) : Sql.Raw(rows.RawName(1), (int)rows.Number(4), (int)rows.Number(5), (int)rows.Number(11)),
                // Not every old version filled in the number of letters.
                (int)(rows.Number(12) > 0 ? rows.Number(12) : rows.Number(11) / 3)));
        }
        using var keys = database.Query("""
            select c.rdb$relation_name, s.rdb$field_name from rdb$relation_constraints c join rdb$index_segments s on s.rdb$index_name = c.rdb$index_name
            where c.rdb$constraint_type = 'PRIMARY KEY' order by c.rdb$relation_name, s.rdb$field_position
            """);
        while (keys.Read())
            if (tables.TryGetValue(keys.RawName(0), out var table)) table.PrimaryKey.Add(keys.RawName(1));
        // Sorted by the readable name, so that repaired names give the same column order on both sides.
        foreach (var table in tables.Values) table.Fields.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return tables.Values.ToList();
    }

    private void ReadData(Database first, List<Table> tables, List<Table> views)
    {
        var queue = new Queue<Table>(Share(first, tables).Concat(views));
        var isView = views.ToHashSet();
        var viewTime = new Stopwatch();
        var effects = new SideEffects(first);
        var failures = new List<Exception>();

        void Work(Database database)
        {
            var hasher = new RowHasher(database, _textCharsets, request.OnlyWrongText);
            while (true)
            {
                Table table;
                lock (queue)
                {
                    if (failures.Count > 0 || !queue.TryDequeue(out table!)) return;
                    if (isView.Contains(table)) viewTime.Start();
                }
                if (isView.Contains(table))
                {
                    Store(_result.Views, viewTime.Elapsed > LimitForAllViews || _result.HasIndexWithoutLibrary ? new TableFingerprint { Name = table.Name, Error = TooSlow } : ReadView(database, hasher, table));
                    continue;
                }
                var stored = table.Fields.Where(field => !field.Computed).ToList();
                var computed = table.Fields.Where(field => field.Computed).ToList();
                if (stored.Count > 0 && !TryReadTable(database, hasher, table, stored)) continue;
                if (computed.Count > 0) Store(_result.Computed, effects.InColumnsOf(table.Raw) ? new TableFingerprint { Name = table.Name, Error = CanChange } : ReadComputed(hasher, table, computed));
            }
        }

        var threads = Enumerable.Range(1, Math.Max(0, request.Threads - 1)).Select(_ => new Thread(() =>
        {
            try
            {
                using var database = Open();
                Work(database);
            }
            catch (Exception error)
            {
                lock (queue) failures.Add(error);
            }
        })).ToList();
        threads.ForEach(thread => thread.Start());
        try { Work(first); }
        catch (Exception error) { lock (queue) failures.Add(error); }
        threads.ForEach(thread => thread.Join());
        if (failures.Count > 0) throw failures[0];
        // Another reader can have finished its share before the damage was found.
        _result.Tables.RemoveAll(table => _result.UnreadableTables.ContainsKey(table.Name));
        _result.Tables.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        _result.Computed.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        _result.Views.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
    }

    private static void Store(List<TableFingerprint> list, TableFingerprint table)
    {
        lock (list)
        {
            if (list.Find(known => known.Name == table.Name) is { } known) known.Add(table);
            else list.Add(table);
        }
    }

    /// <summary>
    /// Large tables first, each split between all readers by the lowest byte of the record number. Every reader goes
    /// through the whole table, side by side with the others, but passing over a row takes a tenth of what reading it does.
    /// Not on a server: there each reader sees another moment, and a row that comes or goes could count twice or never.
    /// </summary>
    private List<Table> Share(Database database, List<Table> tables)
    {
        if (request.Threads < 2 || !File.Exists(request.Database) || _result.HasIndexWithoutLibrary) return tables;
        var large = new HashSet<string>(StringComparer.Ordinal);
        // One pointer page has room for the addresses of 4 MB of rows with pages of 4 KB, and of 60 MB with 16 KB.
        using (var rows = database.Query("""
            select r.rdb$relation_name from rdb$pages p join rdb$relations r on r.rdb$relation_id = p.rdb$relation_id
            where p.rdb$page_type = 4 group by r.rdb$relation_name having count(*) > 1
            """))
            while (rows.Read()) large.Add(rows.RawName(0));
        return
        [
            .. tables.Where(table => large.Contains(table.Raw)).SelectMany(table => Enumerable.Range(0, request.Threads).Select(share =>
                table with { Share = $" where {string.Join(" and ", Bounds(share))}" })),
            .. tables.Where(table => !large.Contains(table.Raw)),
        ];

        // No functions: a database can have declared its own MOD or ASCII_VAL, in a library that is gone.
        IEnumerable<string> Bounds(int share)
        {
            const string lowest = "substring(rdb$db_key from 5 for 1)";
            if (share > 0) yield return $"{lowest} >= x'{256 * share / request.Threads:X2}'";
            if (share < request.Threads - 1) yield return $"{lowest} < x'{256 * (share + 1) / request.Threads:X2}'";
        }
    }

    private static readonly TimeSpan LimitForView = TimeSpan.FromSeconds(10), LimitForAllViews = TimeSpan.FromMinutes(1);

    /// <summary>The error of a view that was given up, which says nothing against the view.</summary>
    public const string TooSlow = "takes too long";

    /// <summary>The same for computed columns that were not read, see <see cref="SideEffects"/>.</summary>
    public const string CanChange = "can change the database";

    /// <summary>A view can take hours, or fail for lack of a library. Neither is lost data.</summary>
    private TableFingerprint ReadView(Database database, RowHasher hasher, Table view)
    {
        try { return database.Within(LimitForView, () => ReadRows(hasher, view, view.Fields, isExtra: true)); }
        catch (FirebirdException error) { return new TableFingerprint { Name = view.Name, Error = error.Code == Database.Cancelled ? TooSlow : error.Message }; }
    }

    /// <summary>Computed columns can fail to calculate, for example when a UDF is missing. That is not lost data.</summary>
    private TableFingerprint ReadComputed(RowHasher hasher, Table table, List<Field> fields)
    {
        try { return ReadRows(hasher, table, fields, isExtra: true); }
        catch (FirebirdException error) { return new TableFingerprint { Name = table.Name, Error = error.Message }; }
    }

    /// <summary>One damaged table does not stop the others from being read, so that all of them can be told at once.</summary>
    private bool TryReadTable(Database database, RowHasher hasher, Table table, List<Field> fields)
    {
        try
        {
            var read = ReadRows(hasher, table, fields);
            Store(_result.Tables, read);
            return true;
        }
        catch (FirebirdException error)
        {
            // A lost connection is no damage, and says nothing about the next table.
            try { database.Scalar("select 1 from rdb$database"); }
            catch (FirebirdException) { throw new FirebirdException($"Table {table.Name} cannot be read.{Environment.NewLine}{error.Message}", error.Code); }
            var dates = FindImpossibleDates(database, table, fields);
            var texts = error.IsText ? FindUnreadableText(hasher, table, fields) : [];
            lock (_result)
            {
                if (texts.Count > 0)
                {
                    if (!_result.UnreadableText.TryGetValue(table.Name, out var known)) _result.UnreadableText[table.Name] = known = new(StringComparer.Ordinal);
                    known.UnionWith(texts);
                }
                _result.UnreadableTables[table.Name] = error.Message.ReplaceLineEndings(" ");
                if (dates != "") _result.ImpossibleDates[table.Name] = dates;
            }
            return false;
        }
    }

    /// <summary>The engine refuses to show such a date, but it still compares it.</summary>
    private static string FindImpossibleDates(Database database, Table table, List<Field> fields)
    {
        var found = new List<string>();
        foreach (var field in fields.Where(field => field.DateType is not null && !field.IsArray))
        {
            var (first, last) = field.DateType == "date" ? ("0001-01-01", "9999-12-31") : ("0001-01-01 00:00:00", "9999-12-31 23:59:59.9999");
            try
            {
                var rows = database.Scalar($"select count(*) from {Sql.Quote(table.Raw)} where {Sql.Quote(field.Raw)} < cast('{first}' as {field.DateType}) or {Sql.Quote(field.Raw)} > cast('{last}' as {field.DateType})");
                if (long.Parse(rows!) is > 0 and var count) found.Add($"{field.Name} in {Words.Count(count, "row")}");
            }
            catch (FirebirdException) { return ""; } // damaged after all
        }
        return string.Join(", ", found);
    }



    /// <summary>A row keeps the form it was stored in, and the engine turns it into the present one when it is read.</summary>
    private List<string> FindUnreadableText(RowHasher hasher, Table table, List<Field> fields)
    {
        bool CanRead(params List<Field> some)
        {
            try { ReadRows(hasher, table, some, isExtra: true); }
            catch (FirebirdException) { return false; }
            return true;
        }
        var suspects = fields.Where(field => field.IsText && !field.IsBlob && !field.IsArray && field.Charset != 0).ToList();
        var others = fields.Except(suspects).ToList();
        // When the name of the table is wrong, none of it can be read.
        return others.Count > 0 && !CanRead([.. others]) ? [] : suspects.Where(field => !CanRead(field)).Select(field => field.Name).ToList();
    }

    /// <param name="isExtra">Not among the rows that tell how far the work is.</param>
    private TableFingerprint ReadRows(RowHasher hasher, Table table, List<Field> fields, bool isExtra = false) =>
        hasher.Read(table, fields, request.PerColumn, rows => progress(table.Name, Interlocked.Add(ref _rows, isExtra ? 0 : rows)));

    private sealed class RowHasher(Database database, TextCharsets? charsets, bool onlyWrong)
    {
        private const int Octets = 1, PlainAscii = 2, UnicodeFss = 3, Utf8 = 4;
        private readonly ArrayBufferWriter<byte> _row = new(4096);
        private readonly byte[] _segment = new byte[65535];

        /// <summary>What the text of each column was typed in, when it is not what the column says.</summary>
        private Encoding?[] _encodings = [];

        /// <summary>The primary key of the row being read, for messages.</summary>
        private Func<string> _rowName = () => "";

        public TableFingerprint Read(Table table, List<Field> fields, bool perColumn, Action<int> progress)
        {
            var result = new TableFingerprint { Name = table.Name };
            var sum = new RowSum();
            var columnSums = perColumn ? new RowSum[fields.Count] : null;
            var arrays = fields.Select(field => field.IsArray ? database.DescribeArray(table.Raw, field.Raw) : null).ToArray();
            _encodings = fields.Select(field => charsets?.For(table.Name, field.Name)).ToArray();
            var pending = 0;
            var key = table.PrimaryKey.Select(raw => fields.FindIndex(field => field.Raw == raw)).Where(i => i >= 0).ToArray();

            using var rows = database.Query($"select {string.Join(", ", fields.Select(field => field.Select))} from {Sql.Quote(table.Raw)}{table.Share}");
            _rowName = () => string.Join(", ", key.Select(i => $"{fields[i].Name} = {rows.Text(i)}"));
            while (rows.Read())
            {
                _row.ResetWrittenCount();
                for (var i = 0; i < fields.Count; i++)
                {
                    var start = _row.WrittenCount;
                    if (rows.IsNull(i))
                    {
                        Write([0]);
                        if (fields[i].NotNull && !fields[i].Computed) CountRow(result, result.ForbiddenNulls, fields[i].Name);
                    }
                    else
                    {
                        Write([1]);
                        WriteValue(rows, i, fields[i], arrays[i], result);
                    }
                    columnSums?[i].Add(_row.WrittenSpan[start..]);
                }
                sum.Add(_row.WrittenSpan);
                result.Rows++;
                if (++pending == 20000) { progress(pending); pending = 0; }
            }
            progress(pending);
            result.Hash = sum.ToString();
            if (columnSums is not null)
                result.ColumnHashes = fields.Select((field, i) => (field.Name, Hash: columnSums[i].ToString())).ToDictionary(x => x.Name, x => x.Hash);
            return result;
        }

        private void WriteValue(Database.Statement rows, int i, Field field, byte[]? array, TableFingerprint result)
        {
            switch (rows.Columns[i].Type)
            {
                case SqlType.Blob:
                    WriteBlob(rows.BlobId(i), field, _encodings[i], result);
                    break;
                case SqlType.Array:
                    var slice = database.ReadArray(rows.BlobId(i), array!);
                    WriteLength(slice.Length);
                    Write(slice);
                    break;
                case SqlType.Text or SqlType.Varying when field.IsChar && field.Charset != Octets:
                    // CHAR padding depends on how wide the engine describes the column, not on what was stored.
                    WriteText(rows.Bytes(i).TrimEnd((byte)' '), field, _encodings[i], result);
                    break;
                case SqlType.Text or SqlType.Varying:
                    WriteText(rows.Bytes(i), field, _encodings[i], result);
                    break;
                default:
                    Write(rows.Bytes(i));
                    break;
            }
        }

        /// <summary>In pieces, because one can be larger than the memory. Only text that is wrong is read again as a whole.</summary>
        private void WriteBlob(long id, Field field, Encoding? encoding, TableFingerprint result)
        {
            var isUnicode = field.IsText && field.Charset is UnicodeFss or Utf8;
            var (isAscii, isAccented) = (field.IsText && field.Charset == PlainAscii, false);
            var check = new Utf8Check();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var length = database.ReadBlob(id, _segment, piece =>
            {
                hash.AppendData(piece.Span);
                if (isUnicode) check.Add(piece.Span);
                if (isAscii && !isAccented) isAccented = !Ascii.IsValid(piece.Span);
            });
            if (isAccented) Count(result.AccentedAscii, field.Name);
            if (isUnicode && (!check.IsValid || encoding is not null && !onlyWrong))
            {
                var text = Examine(database.ReadBlob(id), field, encoding, result);
                WriteLength(text.Length);
                Write(SHA256.HashData(text));
                return;
            }
            WriteLength(length);
            Write(hash.GetHashAndReset());
        }

        private void WriteText(ReadOnlySpan<byte> bytes, Field field, Encoding? encoding, TableFingerprint result)
        {
            bytes = Examine(bytes, field, encoding, result);
            WriteLength(bytes.Length);
            Write(bytes);
        }

        /// <summary>Counts what is wrong with a text, and returns it as it will be in the new database.</summary>
        private ReadOnlySpan<byte> Examine(ReadOnlySpan<byte> bytes, Field field, Encoding? encoding, TableFingerprint result)
        {
            if (field.Charset is UnicodeFss or Utf8 && !Ascii.IsValid(bytes))
            {
                var valid = TextRepair.IsValidUtf8(bytes);
                if (!valid && TextRepair.JoinHalves(bytes) is { } joined)
                {
                    Count(result.SplitLetters, field.Name);
                    // Only the old set keeps halves. The new database has the same ones in the end.
                    if (field.Charset == Utf8) bytes = joined;
                }
                else if (encoding is not null && (onlyWrong ? !valid : field.Charset == UnicodeFss) && TextRepair.TryDecode(encoding, bytes, out var text))
                {
                    // gbak converts every value, so a correct one between wrong ones would be spoiled on both sides.
                    Count(valid ? result.CorrectText : result.RepairedText, field.Name);
                    // The same conversion the repair or the restore makes, so both sides compare equal.
                    bytes = Encoding.UTF8.GetBytes(text);
                }
                else if (!valid)
                {
                    CountRow(result, result.MalformedText, field.Name);
                    if (result.MalformedText[field.Name] <= TableFingerprint.MostSamples) // each column may need another answer
                        result.Samples.Add(new MalformedText($"{result.Name}.{field.Name}", bytes[..Math.Min(bytes.Length, 200)].ToArray(), onlyWrong || field.Charset == UnicodeFss));
                }
            }
            else if (!TextRepair.IsValidAsian(field.Charset, bytes)) CountRow(result, result.BrokenAsianText, field.Name);
            else if (field.Charset is 0 or PlainAscii && !Ascii.IsValid(bytes)) Count(field.Charset == 0 ? result.UndeclaredText : result.AccentedAscii, field.Name);
            if (field.Charset is UnicodeFss or Utf8 && bytes.Length > field.Letters && !field.IsBlob && Letters(bytes) is var letters && letters > field.Letters)
            {
                CountRow(result, result.TooLongText, field.Name);
                result.Longest[field.Name] = Math.Max(letters, result.Longest.GetValueOrDefault(field.Name));
            }
            return bytes;
        }

        /// <summary>As Firebird counts them in UTF-8 and UNICODE_FSS: every byte that begins one.</summary>
        private static int Letters(ReadOnlySpan<byte> text)
        {
            var count = 0;
            foreach (var value in text)
                if ((value & 0xC0) != 0x80) count++;
            return count;
        }

        /// <summary>Counts a row that the new Firebird may refuse, and names the first ones.</summary>
        private void CountRow(TableFingerprint result, Dictionary<string, long> counts, string column)
        {
            Count(counts, column);
            if (counts[column] > TableFingerprint.MostWrongRows || _rowName() is not { Length: > 0 } name) return;
            if (!result.WrongRows.TryGetValue(column, out var names)) result.WrongRows[column] = names = [];
            names.Add(name);
        }

        private static void Count(Dictionary<string, long> counts, string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

        private void WriteLength(long length)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, length);
            Write(bytes);
        }

        private void Write(ReadOnlySpan<byte> bytes) => _row.Write(bytes);
    }
}
