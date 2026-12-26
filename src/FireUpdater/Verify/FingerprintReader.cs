using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Verify;

/// <summary>Reads a whole database into a <see cref="Fingerprint"/>. Runs inside a worker process.</summary>
internal sealed class FingerprintReader(WorkerRequest request, Action<string, long> progress)
{
    private readonly Encoding? _nameEncoding = request.NameCharset is { } name ? TextRepair.ForCharset(name) : null;
    private readonly Encoding? _dataEncoding = request.DataCharset is { } data ? TextRepair.ForCharset(data) : null;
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
        _result.SweepInterval = database.Info(31);
        _result.Shadows = int.Parse(database.Scalar("select count(distinct rdb$shadow_number) from rdb$files where rdb$shadow_number > 0")!);
        _result.Charset = database.Scalar("select rdb$character_set_name from rdb$database") ?? "NONE";
        _result.Owner = database.Scalar("select rdb$owner_name from rdb$relations where rdb$relation_name = 'RDB$DATABASE'") ?? "";

        progress("the structure", 0);
        new ObjectReader(database, _nameEncoding, request.OnlyWrongText, _result).Read();

        var tables = ReadTables(database);
        if (request.OnlyTables is { } only) tables = tables.Where(table => only.Contains(table.Name)).ToList();
        if (!request.StructureOnly) ReadData(database, tables);
        return _result;
    }

    /// <param name="Raw">The name's stored bytes as Latin-1 characters, which is how it goes back into SQL.</param>
    private sealed record Field(string Raw, string Name, bool Computed, bool NotNull, int Charset, bool IsText, bool IsArray);

    private sealed record Table(string Raw, string Name, List<Field> Fields);

    private string Display(string raw)
    {
        var bytes = Encoding.Latin1.GetBytes(raw);
        return _nameEncoding is not null && !(request.OnlyWrongText && TextRepair.IsValidUtf8(bytes)) ? _nameEncoding.GetString(bytes) : TextRepair.Lenient(bytes);
    }

    private List<Table> ReadTables(Database database)
    {
        var hasTypes = database.Scalar("select count(*) from rdb$relation_fields where rdb$relation_name = 'RDB$RELATIONS' and rdb$field_name = 'RDB$RELATION_TYPE'") != "0";
        var tables = new Dictionary<string, Table>(StringComparer.Ordinal);
        using var rows = database.Query($"""
            select r.rdb$relation_name, rf.rdb$field_name,
                case when f.rdb$computed_blr is null then 0 else 1 end,
                case when coalesce(rf.rdb$null_flag, 0) = 1 or coalesce(f.rdb$null_flag, 0) = 1 then 1 else 0 end,
                coalesce(f.rdb$character_set_id, 0), f.rdb$field_type, coalesce(f.rdb$field_sub_type, 0), coalesce(f.rdb$dimensions, 0),
                case when r.rdb$external_file is null then 0 else 1 end,
                {(hasTypes ? "coalesce(r.rdb$relation_type, 0)" : "0")}
            from rdb$relations r
            join rdb$relation_fields rf on rf.rdb$relation_name = r.rdb$relation_name
            join rdb$fields f on f.rdb$field_name = rf.rdb$field_source
            where coalesce(r.rdb$system_flag, 0) = 0 and r.rdb$view_blr is null
            order by r.rdb$relation_name, rf.rdb$field_name
            """);
        while (rows.Read())
        {
            var raw = rows.RawName(0);
            if (rows.Number(8) == 1)
            {
                if (!_result.ExternalTables.Contains(Display(raw))) _result.ExternalTables.Add(Display(raw));
                continue;
            }
            if (rows.Number(9) is 4 or 5) continue; // a global temporary table never has rows for a new connection
            if (!tables.TryGetValue(raw, out var table)) tables[raw] = table = new Table(raw, Display(raw), []);
            var isText = rows.Number(5) is 14 or 37 || (rows.Number(5) == 261 && rows.Number(6) == 1);
            table.Fields.Add(new Field(rows.RawName(1), Display(rows.RawName(1)), rows.Number(2) == 1, rows.Number(3) == 1, (int)rows.Number(4), isText, rows.Number(7) > 0));
        }
        // Sorted by the readable name, so that repaired names give the same column order on both sides.
        foreach (var table in tables.Values) table.Fields.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return tables.Values.ToList();
    }

    private void ReadData(Database first, List<Table> tables)
    {
        var queue = new Queue<Table>(tables);
        var failures = new List<Exception>();

        void Work(Database database)
        {
            var hasher = new RowHasher(database, _dataEncoding, request.OnlyWrongText);
            while (true)
            {
                Table table;
                lock (queue)
                {
                    if (failures.Count > 0 || !queue.TryDequeue(out table!)) return;
                }
                var stored = table.Fields.Where(field => !field.Computed).ToList();
                var computed = table.Fields.Where(field => field.Computed).ToList();
                if (stored.Count > 0) Store(_result.Tables, ReadTable(hasher, table, stored));
                if (computed.Count > 0) Store(_result.Computed, ReadComputed(hasher, table, computed));
            }
        }

        void Store(List<TableFingerprint> list, TableFingerprint table) { lock (list) list.Add(table); }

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
        _result.Tables.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        _result.Computed.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
    }

    /// <summary>Computed columns can fail to calculate, for example when a UDF is missing. That is not lost data.</summary>
    private TableFingerprint ReadComputed(RowHasher hasher, Table table, List<Field> fields)
    {
        try { return ReadRows(hasher, table, fields); }
        catch (FirebirdException error) { return new TableFingerprint { Name = table.Name, Error = error.Message }; }
    }

    private TableFingerprint ReadTable(RowHasher hasher, Table table, List<Field> fields)
    {
        try { return ReadRows(hasher, table, fields); }
        catch (FirebirdException error)
        {
            throw new FirebirdException($"Table {table.Name} cannot be read.{Environment.NewLine}{error.Message}", error.Code);
        }
    }

    private TableFingerprint ReadRows(RowHasher hasher, Table table, List<Field> fields) =>
        hasher.Read(table, fields, request.PerColumn, rows => progress(table.Name, Interlocked.Add(ref _rows, rows)));

    private sealed class RowHasher(Database database, Encoding? dataEncoding, bool onlyWrong)
    {
        private const int Octets = 1, UnicodeFss = 3, Utf8 = 4;
        private readonly ArrayBufferWriter<byte> _row = new(4096);
        private readonly byte[] _segment = new byte[65535];

        public TableFingerprint Read(Table table, List<Field> fields, bool perColumn, Action<int> progress)
        {
            var result = new TableFingerprint { Name = table.Name };
            var sum = new RowSum();
            var columnSums = perColumn ? new RowSum[fields.Count] : null;
            var arrays = fields.Select(field => field.IsArray ? database.DescribeArray(table.Raw, field.Raw) : null).ToArray();
            var pending = 0;

            using var rows = database.Query($"select {string.Join(", ", fields.Select(field => Sql.Quote(field.Raw)))} from {Sql.Quote(table.Raw)}");
            while (rows.Read())
            {
                _row.ResetWrittenCount();
                for (var i = 0; i < fields.Count; i++)
                {
                    var start = _row.WrittenCount;
                    if (rows.IsNull(i))
                    {
                        Write([0]);
                        if (fields[i].NotNull && !fields[i].Computed) Count(result.ForbiddenNulls, fields[i].Name);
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
                case SqlType.Blob when field.IsText && field.Charset is UnicodeFss or Utf8:
                    WriteText(database.ReadBlob(rows.BlobId(i)), field, result);
                    break;
                case SqlType.Blob:
                    using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        WriteLength(database.ReadBlob(rows.BlobId(i), _segment, piece => hash.AppendData(piece.Span)));
                        Write(hash.GetHashAndReset());
                    }
                    break;
                case SqlType.Array:
                    var slice = database.ReadArray(rows.BlobId(i), array!);
                    WriteLength(slice.Length);
                    Write(slice);
                    break;
                case SqlType.Text when field.Charset != Octets:
                    // CHAR padding depends on how wide the engine describes the column, not on what was stored.
                    WriteText(rows.Bytes(i).TrimEnd((byte)' '), field, result);
                    break;
                case SqlType.Text or SqlType.Varying:
                    WriteText(rows.Bytes(i), field, result);
                    break;
                default:
                    Write(rows.Bytes(i));
                    break;
            }
        }

        private void WriteText(ReadOnlySpan<byte> bytes, Field field, TableFingerprint result)
        {
            if (field.Charset is UnicodeFss or Utf8 && !Ascii.IsValid(bytes))
            {
                var valid = TextRepair.IsValidUtf8(bytes);
                if (dataEncoding is not null && (onlyWrong ? !valid : field.Charset == UnicodeFss) && TextRepair.TryDecode(dataEncoding, bytes, out var text))
                {
                    // gbak converts every value, so a correct one between wrong ones would be spoiled on both sides.
                    Count(valid ? result.CorrectText : result.RepairedText, field.Name);
                    // The same conversion the repair or the restore makes, so both sides compare equal.
                    bytes = Encoding.UTF8.GetBytes(text);
                }
                else if (!valid)
                {
                    Count(result.MalformedText, field.Name);
                    if (result.Samples.Count < 20)
                        result.Samples.Add(new MalformedText($"{result.Name}.{field.Name}", bytes[..Math.Min(bytes.Length, 200)].ToArray(), onlyWrong || field.Charset == UnicodeFss));
                }
            }
            WriteLength(bytes.Length);
            Write(bytes);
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
