using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace FireUpdater.Firebird;

internal sealed class FirebirdException(string message, int code) : Exception(message)
{
    /// <summary>Firebird's own error number, for the few errors the program handles itself.</summary>
    public int Code => code;

    /// <summary>For a connection that could not be made, or that ended (the network errors of iberror.h), and for a file that this engine does not take. Null for all others.</summary>
    public string? Advice => code switch
    {
        _ when IsConnectionLost => "The server may have stopped. See whether it runs and can be reached, then start this again.",
        LoginMethods => LoginMethodsAdvice,
        NoUsers => NoUsersAdvice,
        335544323 or 335544379 => "A Firebird on another kind of computer may have made this file. Make a backup there (gbak -b DATABASE BACKUP), and give that to FireUpdater: a backup can be read on every computer. If the file comes from a PC, it is damaged.",
        _ => null,
    };

    /// <summary>
    /// The network errors of iberror.h. While a connection is being made nothing has happened yet, so that is tried once
    /// more: an upgrade of hours makes many connections.
    /// </summary>
    public bool IsConnectionLost => code is 335544421 or 335544721 or 335544722 or 335544726 or 335544727 or 335544741;

    public const int LostPause = 1000;

    /// <summary>What a server answers that allows none of the ways to sign in that were offered. It tells only its own log why.</summary>
    public const int LoginMethods = 335545106;

    /// <summary>A server of 3.0 or later that was unpacked from a zip has no users at all, also no SYSDBA.</summary>
    public const int NoUsers = 335545029;

    public const string NoUsersAdvice = "This server is new and has no users yet. On its computer, stop the Firebird server, open a command prompt in its folder, type these three lines, and start the server again:\nisql -user SYSDBA security.db\ncreate user SYSDBA password 'A PASSWORD OF YOUR OWN';\nexit;";

    public const string LoginMethodsAdvice = "The name and password may well be right, but the server allows none of the ways to sign in that this program knows. In the server's firebird.conf, add Srp256 to AuthServer, and restart it. The account has to be one of the plugin Srp then.";

    /// <summary>
    /// The engine has many words for a damaged file. A page without sense can look encrypted, though files that are were
    /// refused by their header, and a character set that every database has can be missing. A file that was cut short
    /// cannot be read at its end. The numbers are those of iberror.h.
    /// </summary>
    public bool IsDamage => code is 335544325 or 335544333 or 335544335 or 335544346 or 335544403 or 335544405 or 335544649 or 335544650 or 335545039 or 335545043 or 335545270
        || code == 335544344 && TellsDamage(Message);

    /// <summary>Text that is not valid in the character set of its column now, or has no such letter there.</summary>
    public bool IsText => Message.Contains("Malformed string", StringComparison.Ordinal) || Message.Contains("Cannot transliterate character", StringComparison.Ordinal);

    /// <summary>The same in what gbak prints, which is always English.</summary>
    public static bool TellsDamage(string message) =>
        message.Contains("appears corrupt", StringComparison.Ordinal) || message.Contains("appears encrypted", StringComparison.Ordinal) || message.Contains("consistency check", StringComparison.Ordinal)
        || message.Contains("Error while trying to read from file", StringComparison.Ordinal);

    public const string DamageAdvice = "Only a person can decide what to do about a damaged file, because a repair can lose rows: go back to an older backup, or repair a copy with the old Firebird's gfix -validate -full and gfix -mend, "
        + "and compare what is left.";

    public static bool IsForbidden(string message) => message.Contains("no permission for ", StringComparison.Ordinal) && !message.Contains(NoWriting, StringComparison.Ordinal);

    /// <summary>A function of a library, or a routine of a plug-in, that is not here.</summary>
    public static bool IsMissingLibrary(string message) =>
        MissingLibrary.Any(words => message.Contains(words, StringComparison.Ordinal));

    private static readonly string[] MissingLibrary = ["module name or entrypoint could not be found", "UDR module not loaded", "Entry point not found", "not returned by the external engine plugin", "External engine "];

    private const string NoWriting = "no permission for read-write access to database";

    public const string RightsAdvice = "Use the login that owns the database, or SYSDBA: --user, and --to-user for the new server.";

    /// <summary>
    /// A virus scanner, or the engine of a process that has just ended, can hold a file for a moment. Matches
    /// Firebird's own words only, because Windows adds its part in the user's language. In brackets follows what failed:
    /// open, create, or force write, for which the engine opens a file once more. When it can only read the file by then, it
    /// speaks of a permission.
    /// </summary>
    public static bool IsBusyFile(string message) =>
        message.Contains("\"CreateFile (", StringComparison.Ordinal) || message.Contains(NoWriting, StringComparison.Ordinal) || message.Contains("by another engine instance in another Windows session", StringComparison.Ordinal) || IsBusyMemory(message);

    /// <summary>The memory that all Firebird programs of a computer share, when one starts it up while another is just ending. Servers have it too.</summary>
    public static bool IsBusyMemory(string message) =>
        message.Contains("Shared memory area is probably already created", StringComparison.Ordinal) || message.Contains("sh_mem_length_mapped is 0", StringComparison.Ordinal);

    public const int BusyRetries = 40, BusyPause = 250;

    /// <summary>
    /// Since 3.0 all Firebird programs of a computer are on one list, and tell each other about new databases and users. One
    /// that does not answer for ten seconds makes the others fail. A program that was ended by force stays on that list, and
    /// counts as running once Windows gives its number to another one. 4.0 can also wait for memory that another program should
    /// have prepared. Several that wait for it keep each other waiting, and give up after some minutes.
    /// </summary>
    public static UserException? Unanswered(string message) =>
        message.Contains("Timeout when waiting callback from other", StringComparison.Ordinal) || message.Contains("Wait for shared memory initialization timed out", StringComparison.Ordinal)
            ? new("Firebird waited for another program on this computer that uses Firebird, and it did not answer.",
                "That program is frozen, or was ended by force. Close it, restart the Firebird service if there is one, or restart the computer. Then run this again. Nothing is wrong with the database.")
            : null;
}

/// <summary>One connection with one read-only snapshot transaction, or a writable one when asked for.</summary>
internal sealed unsafe class Database : IDisposable
{
    private uint _handle;
    private uint _transaction;
    private readonly bool _writable;

    /// <param name="charset">NONE returns text exactly as stored. UTF8 is for running statements.</param>
    /// <param name="turnInto">Changes the dialect of the database itself.</param>
    /// <param name="resetIcu">Takes its Unicode collations over to the ICU library that is here, since 3.0.</param>
    public Database(string name, string? user, string? password, string charset = "NONE", bool writable = false, int dialect = 3, int? turnInto = null, bool resetIcu = false)
    {
        _writable = writable;
        Dialect = dialect;
        _sqlEncoding = charset == "NONE" ? Encoding.Latin1 : Encoding.UTF8;
        var dpb = new List<byte> { 1 };
        void Add(byte tag, byte[] value) { dpb.Add(tag); dpb.Add((byte)value.Length); dpb.AddRange(value); }
        Add(28, AnsiPath.EncodeLogin(string.IsNullOrEmpty(user) ? "SYSDBA" : user));
        if (!string.IsNullOrEmpty(password)) Add(29, AnsiPath.EncodeLogin(password));
        Add(48, Encoding.ASCII.GetBytes(charset));
        if (turnInto is { } number) Add(65, [(byte)number]);
        if (resetIcu) Add(89, [1]);
        // Skip database triggers: one that logs every connection would write to a source on a server, and fail on a
        // read-only copy. Only the owner and SYSDBA may; others connect as any program does.
        Add(NoTriggers, [1]);

        var path = AnsiPath.Encode(name);
        fixed (byte* pathPointer = path)
        fixed (byte* dpbPointer = dpb.ToArray())
        fixed (uint* handle = &_handle)
        {
            var status = stackalloc nint[Isc.StatusLength];
            for (var attempt = 0; Isc.isc_attach_database(status, (short)path.Length, pathPointer, handle, (short)dpb.Count, dpbPointer) != 0; attempt++)
            {
                var error = ToException(status);
                if (error.Code == NotTheOwner && dpb[^3] == NoTriggers)
                {
                    dpb.RemoveRange(dpb.Count - 3, 3);
                    continue;
                }
                if (attempt == 0 && error.IsConnectionLost)
                {
                    Thread.Sleep(FirebirdException.LostPause);
                    continue;
                }
                // A file that does not exist gives the message of a busy one, and waiting does not help.
                var isBusy = FirebirdException.IsBusyMemory(error.Message) || FirebirdException.IsBusyFile(error.Message) && File.Exists(name);
                if (attempt == FirebirdException.BusyRetries || !isBusy) throw error;
                Thread.Sleep(FirebirdException.BusyPause);
            }
        }
        Begin();
    }

    /// <summary>
    /// Makes an empty database and removes it again, to know beforehand whether that is possible there. It never replaces
    /// anything: the engine only does that when it is told to.
    /// </summary>
    public static void TryToCreate(string name, string user, string password)
    {
        byte[] path = AnsiPath.Encode(name), login = AnsiPath.EncodeLogin(user), secret = AnsiPath.EncodeLogin(password);
        byte[] dpb = [1, 28, (byte)login.Length, .. login, 29, (byte)secret.Length, .. secret];
        uint handle = 0;
        var status = stackalloc nint[Isc.StatusLength];
        fixed (byte* pathPointer = path)
        fixed (byte* dpbPointer = dpb)
            Check(status, Isc.isc_create_database(status, (ushort)path.Length, pathPointer, &handle, (ushort)dpb.Length, dpbPointer, 0));
        if (Isc.isc_drop_database(status, &handle) == 0) return;
        var error = ToException(status);
        Isc.isc_detach_database(status, &handle);
        throw new UserException(error.Message, $"An empty database is left on the server. Delete it there: {name}");
    }

    private const byte NoTriggers = 72;
    private const int NotTheOwner = 335544788;

    public int Dialect { get; set; }

    /// <summary>On a NONE connection text passes through untouched, so SQL may carry names as raw bytes.</summary>
    private readonly Encoding _sqlEncoding;

    public void Commit() { End(commit: true); Begin(); }

    public void Rollback() { End(commit: false); Begin(); }

    private void Begin()
    {
        // version3, then: read|write, concurrency (a stable snapshot), nowait, no_auto_undo. Without the last, the engine
        // remembers every change of a transaction in memory.
        byte* parameters = stackalloc byte[] { 3, (byte)(_writable ? 9 : 8), 2, 7, 20 };
        fixed (uint* handle = &_handle)
        fixed (uint* transaction = &_transaction)
        {
            var block = new Isc.TransactionBlock { Database = handle, Length = 5, Parameters = parameters };
            var status = stackalloc nint[Isc.StatusLength];
            Check(status, Isc.isc_start_multiple(status, transaction, 1, &block));
        }
    }

    private void End(bool commit)
    {
        if (_transaction == 0) return;
        fixed (uint* transaction = &_transaction)
        {
            var status = stackalloc nint[Isc.StatusLength];
            var result = commit ? Isc.isc_commit_transaction(status, transaction) : Isc.isc_rollback_transaction(status, transaction);
            if (result == 0) return;
            var error = ToException(status);
            if (commit) Isc.isc_rollback_transaction(status, transaction);
            _transaction = 0;
            throw error;
        }
    }

    /// <summary>Runs a statement that returns no rows.</summary>
    /// <param name="blobs">Ids from <see cref="CreateBlob"/> for the statement's parameters.</param>
    public void Execute(string sql, params long[] blobs)
    {
        using var statement = new Statement(this, sql, blobs);
    }

    public long CreateBlob(ReadOnlySpan<byte> content)
    {
        long id = 0;
        uint blob = 0;
        var status = stackalloc nint[Isc.StatusLength];
        fixed (uint* handle = &_handle)
        fixed (uint* transaction = &_transaction)
        fixed (byte* data = content)
        {
            Check(status, Isc.isc_create_blob2(status, handle, transaction, &blob, &id, 0, null));
            for (var at = 0; at < content.Length; at += 32000)
                Check(status, Isc.isc_put_segment(status, &blob, (ushort)Math.Min(32000, content.Length - at), data + at));
            Check(status, Isc.isc_close_blob(status, &blob));
        }
        return id;
    }

    public Statement Query(string sql) => new(this, sql);

    /// <summary>The first column of the first row as text, or null.</summary>
    public string? Scalar(string sql)
    {
        using var rows = Query(sql);
        return rows.Read() ? rows.Text(0) : null;
    }

    /// <summary>Asks the engine for one number about the database (an isc_info item).</summary>
    public long Info(byte item)
    {
        var bytes = InfoBytes(item);
        return bytes.Length switch { 0 => 0, 1 => bytes[0], 2 => BinaryPrimitives.ReadInt16LittleEndian(bytes), 4 => BinaryPrimitives.ReadInt32LittleEndian(bytes), _ => BinaryPrimitives.ReadInt64LittleEndian(bytes) };
    }

    /// <summary>For example "WI-V2.5.9.27139 Firebird 2.5".</summary>
    public string EngineVersion()
    {
        // isc_info_firebird_version: a count, then length-prefixed strings. The first is the engine.
        var bytes = InfoBytes(103);
        return bytes.Length < 2 ? "" : Encoding.ASCII.GetString(bytes, 2, Math.Min(bytes[1], bytes.Length - 2));
    }

    /// <summary>Transactions over two databases that were prepared and never finished. At most the first hundred or so.</summary>
    public List<long> LimboTransactions()
    {
        const byte limbo = 16; // isc_info_limbo, once for each transaction
        var found = new List<long>();
        var bytes = InfoBuffer(limbo);
        for (var at = 0; at + 3 <= bytes.Length && bytes[at] == limbo;)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 1));
            found.Add(length >= 8 ? BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 3)) : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 3)));
            at += 3 + length;
        }
        return found;
    }

    private byte[] InfoBytes(byte item)
    {
        var buffer = InfoBuffer(item);
        return buffer[0] != item ? [] : buffer[3..(3 + BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(1)))];
    }

    private byte[] InfoBuffer(byte item)
    {
        var buffer = stackalloc byte[1024];
        fixed (uint* handle = &_handle)
        {
            var status = stackalloc nint[Isc.StatusLength];
            Check(status, Isc.isc_database_info(status, handle, 1, &item, 1024, buffer));
        }
        return new ReadOnlySpan<byte>(buffer, 1024).ToArray();
    }

    /// <summary>Feeds a blob's content to <paramref name="sink"/> in pieces and returns its length.</summary>
    public long ReadBlob(long id, byte[] buffer, Action<ReadOnlyMemory<byte>> sink)
    {
        long total = 0;
        uint blob = 0;
        var status = stackalloc nint[Isc.StatusLength];
        fixed (uint* handle = &_handle)
        fixed (uint* transaction = &_transaction)
        fixed (byte* data = buffer)
        {
            Check(status, Isc.isc_open_blob2(status, handle, transaction, &blob, &id, 0, null));
            while (true)
            {
                ushort length;
                var result = Isc.isc_get_segment(status, &blob, &length, (ushort)Math.Min(buffer.Length, 65535), data);
                if (result == Isc.SegmentsEnd) break;
                if (result != 0 && result != Isc.SegmentPartial)
                {
                    var error = ToException(status);
                    Isc.isc_close_blob(status, &blob);
                    throw error;
                }
                sink(buffer.AsMemory(0, length));
                total += length;
            }
            Check(status, Isc.isc_close_blob(status, &blob));
        }
        return total;
    }

    public byte[] ReadBlob(long id)
    {
        var content = new MemoryStream();
        ReadBlob(id, new byte[32768], piece =>
        {
            if (content.Length + piece.Length > Array.MaxLength) throw new UserException("A text of more than 2 GB is not valid in its character set.", "That is too large to be corrected here. Correct or remove it in the original, then run this again.");
            content.Write(piece.Span);
        });
        return content.ToArray();
    }

    /// <summary>The bounds and element type of an array column, for <see cref="ReadArray"/>.</summary>
    public byte[] DescribeArray(string relation, string field)
    {
        var descriptor = new byte[136];
        var status = stackalloc nint[Isc.StatusLength];
        fixed (uint* handle = &_handle)
        fixed (uint* transaction = &_transaction)
        fixed (byte* relationPointer = _sqlEncoding.GetBytes(relation + "\0"))
        fixed (byte* fieldPointer = _sqlEncoding.GetBytes(field + "\0"))
        fixed (byte* target = descriptor)
            Check(status, Isc.isc_array_lookup_bounds(status, handle, transaction, relationPointer, fieldPointer, target));
        return descriptor;
    }

    public byte[] ReadArray(long id, byte[] descriptor)
    {
        // dtype @0, element length @2, dimensions @68, bounds (lower, upper as 16-bit) @72
        var element = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(2)) + (descriptor[0] == 37 ? 2 : 0);
        var size = element;
        for (var i = 0; i < BinaryPrimitives.ReadInt16LittleEndian(descriptor.AsSpan(68)); i++)
        {
            var bounds = descriptor.AsSpan(72 + i * 4);
            size *= BinaryPrimitives.ReadInt16LittleEndian(bounds[2..]) - BinaryPrimitives.ReadInt16LittleEndian(bounds) + 1;
        }
        var slice = new byte[size];
        var status = stackalloc nint[Isc.StatusLength];
        fixed (uint* handle = &_handle)
        fixed (uint* transaction = &_transaction)
        fixed (byte* descriptorPointer = descriptor)
        fixed (byte* target = slice)
            Check(status, Isc.isc_array_get_slice(status, handle, transaction, &id, descriptorPointer, target, &size));
        return slice;
    }

    /// <summary>The version text of a server, which needs no database on it.</summary>
    public static string ServerVersion(string host, string user, string password)
    {
        var status = stackalloc nint[Isc.StatusLength];
        var service = AttachService(status, host, user, password);
        try { return Encoding.ASCII.GetString(Ask(status, service, 55, 512)); } // isc_info_svc_server_version
        finally { Isc.isc_service_detach(status, &service); }
    }

    /// <summary>The accounts of a running 2.x server, which has no tables for them. It does not give out their passwords.</summary>
    public static List<DatabaseUser> ServerUsers(string host, string user, string password)
    {
        var status = stackalloc nint[Isc.StatusLength];
        var service = AttachService(status, host, user, password);
        try
        {
            // isc_action_svc_display_user_adm says who is an administrator. 2.0 and 2.1 only know isc_action_svc_display_user.
            byte withAdmins = 29, plain = 7; // both only read; their neighbours do not
            if (Isc.isc_service_start(status, &service, null, 1, &withAdmins) != 0) Check(status, Isc.isc_service_start(status, &service, null, 1, &plain));
            var all = new List<byte>();
            while (Ask(status, service, 68, 60000) is { Length: > 0 } part) all.AddRange(part); // isc_info_svc_get_users
            var data = all.ToArray();
            var users = new List<DatabaseUser>();
            for (var at = 0; at < data.Length;)
            {
                var tag = data[at++];
                if (tag is 5 or 6 or 13) // numbers: Unix ids, and the administrator flag
                {
                    if (tag == 13 && BitConverter.ToInt32(data, at) != 0) users[^1] = users[^1] with { Admin = true };
                    at += 4;
                    continue;
                }
                var length = BitConverter.ToUInt16(data, at);
                var text = TextRepair.Lenient(data.AsSpan(at + 2, length));
                at += 2 + length;
                if (tag == 7) users.Add(new DatabaseUser(text, null, null, null, false, null, null, null, true));
                else users[^1] = tag switch { 10 => users[^1] with { First = text }, 11 => users[^1] with { Middle = text }, 12 => users[^1] with { Last = text }, _ => users[^1] };
            }
            return users;
        }
        finally { Isc.isc_service_detach(status, &service); }
    }

    private static uint AttachService(nint* status, string host, string user, string password)
    {
        var spb = new List<byte> { 2, 2 };
        void Add(byte tag, string value) { var bytes = AnsiPath.EncodeLogin(value); spb.Add(tag); spb.Add((byte)bytes.Length); spb.AddRange(bytes); }
        Add(28, user);
        Add(29, password);
        var name = Encoding.Latin1.GetBytes($"{host}:service_mgr");
        uint service = 0;
        fixed (byte* namePointer = name)
        fixed (byte* spbPointer = spb.ToArray())
            for (var attempt = 0; Isc.isc_service_attach(status, (ushort)name.Length, namePointer, &service, (ushort)spb.Count, spbPointer) != 0; attempt++)
            {
                var error = ToException(status);
                if (attempt > 0 || !error.IsConnectionLost) throw error;
                Thread.Sleep(FirebirdException.LostPause);
            }
        return service;
    }

    /// <summary>What a service answers to one question, or nothing when it has no more.</summary>
    private static byte[] Ask(nint* status, uint service, byte request, int size)
    {
        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
            Check(status, Isc.isc_service_query(status, &service, null, 0, null, 1, &request, (ushort)size, pointer));
        return buffer[0] == request ? buffer[3..(3 + BitConverter.ToUInt16(buffer, 1))] : [];
    }

    internal static void Check(nint* status, nint result)
    {
        if (result != 0) throw ToException(status);
    }

    private static FirebirdException ToException(nint* status)
    {
        var code = (int)status[1];
        var lines = new List<string>();
        var buffer = stackalloc byte[1024];
        var next = status;
        while (Isc.fb_interpret(buffer, 1024, &next) != 0)
            lines.Add(TextRepair.Lenient(new ReadOnlySpan<byte>(buffer, 1024)[..new ReadOnlySpan<byte>(buffer, 1024).IndexOf((byte)0)]));
        return new FirebirdException(string.Join(Environment.NewLine, lines), code);
    }

    public const int Cancelled = 335544794;

    /// <summary>Runs something that fails with <see cref="Cancelled"/> when the engine takes longer than this.</summary>
    public T Within<T>(TimeSpan limit, Func<T> work)
    {
        const ushort raise = 3;
        var isCancelled = false;
        using var stopped = new ManualResetEvent(false);
        var timer = new Timer(_ =>
        {
            isCancelled = true;
            var status = stackalloc nint[Isc.StatusLength];
            fixed (uint* handle = &_handle) Isc.fb_cancel_operation(status, handle, raise);
        }, null, limit, Timeout.InfiniteTimeSpan);
        try { return work(); }
        finally
        {
            timer.Dispose(stopped);
            stopped.WaitOne();
            // One that came too late would hit the next query instead.
            if (isCancelled) try { Scalar("select 1 from rdb$database"); } catch (FirebirdException) { }
        }
    }

    public void Dispose()
    {
        if (_handle == 0) return;
        try { End(commit: false); } catch (FirebirdException) { } // the connection is going away anyway
        fixed (uint* handle = &_handle)
        {
            var status = stackalloc nint[Isc.StatusLength];
            Isc.isc_detach_database(status, handle);
        }
        _handle = 0;
    }

    /// <summary>A running statement. Values are read from the row buffer the engine fills.</summary>
    internal sealed class Statement : IDisposable
    {
        private readonly Database _database;
        private readonly byte* _sqlda;
        private byte* _row;
        private uint _handle;

        public Statement(Database database, string sql, long[]? blobs = null)
        {
            _database = database;
            var text = database._sqlEncoding.GetBytes(sql + "\0");
            var status = stackalloc nint[Isc.StatusLength];
            const int guess = 32;
            _sqlda = Allocate(guess);
            try
            {
                fixed (uint* db = &database._handle)
                fixed (uint* transaction = &database._transaction)
                fixed (uint* handle = &_handle)
                fixed (byte* sqlPointer = text)
                {
                    Check(status, Isc.isc_dsql_allocate_statement(status, db, handle));
                    Check(status, Isc.isc_dsql_prepare(status, transaction, handle, 0, sqlPointer, (ushort)database.Dialect, _sqlda));
                    var columns = *(short*)(_sqlda + Isc.Sqlda.Used);
                    if (columns > guess)
                    {
                        NativeMemory.Free(_sqlda);
                        _sqlda = Allocate(columns);
                        Check(status, Isc.isc_dsql_describe(status, handle, 1, _sqlda));
                    }
                    Columns = new Column[columns];
                    Bind();
                    if (blobs is not { Length: > 0 }) Check(status, Isc.isc_dsql_execute(status, transaction, handle, 1, null));
                    else ExecuteWith(blobs, status, transaction, handle);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static void ExecuteWith(long[] blobs, nint* status, uint* transaction, uint* handle)
        {
            var input = Allocate(blobs.Length);
            try
            {
                *(short*)(input + Isc.Sqlda.Used) = (short)blobs.Length;
                fixed (long* ids = blobs)
                {
                    for (var i = 0; i < blobs.Length; i++)
                    {
                        var item = input + Isc.Sqlda.HeaderSize + i * Isc.Sqlda.ItemSize;
                        *(short*)(item + Isc.Sqlda.Type) = (short)SqlType.Blob;
                        *(short*)(item + Isc.Sqlda.Length) = 8;
                        *(byte**)(item + Isc.Sqlda.Data) = (byte*)(ids + i);
                    }
                    Check(status, Isc.isc_dsql_execute(status, transaction, handle, 1, input));
                }
            }
            finally { NativeMemory.Free(input); }
        }

        public Column[] Columns { get; private set; } = [];

        private static byte* Allocate(int columns)
        {
            var sqlda = (byte*)NativeMemory.AllocZeroed((nuint)(Isc.Sqlda.HeaderSize + columns * Isc.Sqlda.ItemSize));
            *(short*)(sqlda + Isc.Sqlda.Version) = 1;
            *(short*)(sqlda + Isc.Sqlda.Allocated) = (short)columns;
            return sqlda;
        }

        private void Bind()
        {
            var size = 0;
            for (var i = 0; i < Columns.Length; i++)
            {
                var item = _sqlda + Isc.Sqlda.HeaderSize + i * Isc.Sqlda.ItemSize;
                var type = (SqlType)(*(short*)(item + Isc.Sqlda.Type) & ~1);
                var length = *(ushort*)(item + Isc.Sqlda.Length);
                size = (size + 15) & ~15;
                Columns[i] = new Column(type, *(short*)(item + Isc.Sqlda.Scale), *(short*)(item + Isc.Sqlda.SubType), length, size);
                size += length + (type == SqlType.Varying ? 2 : 0);
            }
            var indicators = (size + 15) & ~15;
            _row = (byte*)NativeMemory.AllocZeroed((nuint)(indicators + Columns.Length * 2 + 16));
            for (var i = 0; i < Columns.Length; i++)
            {
                var item = _sqlda + Isc.Sqlda.HeaderSize + i * Isc.Sqlda.ItemSize;
                *(short*)(item + Isc.Sqlda.Type) |= 1; // always ask for the NULL indicator, even for NOT NULL columns
                *(byte**)(item + Isc.Sqlda.Data) = _row + Columns[i].Offset;
                *(byte**)(item + Isc.Sqlda.Indicator) = _row + indicators + i * 2;
            }
            _indicators = (short*)(_row + indicators);
        }

        private short* _indicators;

        public bool Read()
        {
            var status = stackalloc nint[Isc.StatusLength];
            fixed (uint* handle = &_handle)
            {
                var result = Isc.isc_dsql_fetch(status, handle, 1, _sqlda);
                if (result == Isc.EndOfRows) return false;
                Check(status, result);
                return true;
            }
        }

        public bool IsNull(int column) => _indicators[column] < 0;

        /// <summary>The value's bytes, without the length prefix or unused space.</summary>
        public ReadOnlySpan<byte> Bytes(int column)
        {
            ref readonly var info = ref Columns[column];
            var data = _row + info.Offset;
            return info.Type switch
            {
                SqlType.Varying => new(data + 2, *(ushort*)data),
                SqlType.TimestampTz or SqlType.TimestampTzEx => new(data, 10), // the rest is padding
                SqlType.TimeTz or SqlType.TimeTzEx => new(data, 6),
                _ => new(data, info.Length),
            };
        }

        public long BlobId(int column) => *(long*)(_row + Columns[column].Offset);

        /// <summary>Text of a character or number column; null when the value is NULL. Not for blobs.</summary>
        public string? Text(int column)
        {
            if (IsNull(column)) return null;
            var bytes = Bytes(column);
            return Columns[column].Type switch
            {
                SqlType.Text or SqlType.Varying => TextRepair.Lenient(bytes).TrimEnd(' ', '\0'),
                SqlType.Short => Scaled(BinaryPrimitives.ReadInt16LittleEndian(bytes), Columns[column].Scale),
                SqlType.Long => Scaled(BinaryPrimitives.ReadInt32LittleEndian(bytes), Columns[column].Scale),
                SqlType.Int64 => Scaled(BinaryPrimitives.ReadInt64LittleEndian(bytes), Columns[column].Scale),
                SqlType.Double => BinaryPrimitives.ReadDoubleLittleEndian(bytes).ToString("R"),
                SqlType.Date => Day(bytes),
                SqlType.Timestamp => $"{Day(bytes)} {TimeSpan.FromTicks(BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) * (TimeSpan.TicksPerMillisecond / 10)):hh\\:mm\\:ss\\.ffff}",
                SqlType.Boolean => bytes[0] != 0 ? "true" : "false",
                _ => Convert.ToHexString(bytes),
            };
        }

        private static string Scaled(long value, short scale) => scale == 0 ? value.ToString() : (value / (decimal)Math.Pow(10, -scale)).ToString($"F{-scale}");

        /// <summary>Firebird counts days from 17 November 1858.</summary>
        private static string Day(ReadOnlySpan<byte> bytes) =>
            BinaryPrimitives.ReadInt32LittleEndian(bytes) is > -678576 and < 2973484 and var days ? new DateTime(1858, 11, 17).AddDays(days).ToString("yyyy-MM-dd") : "a date outside the years 1 to 9999";

        /// <summary>A name's stored bytes, one character per byte, to use in SQL on a NONE connection.</summary>
        public string RawName(int column) => Encoding.Latin1.GetString(Bytes(column)).TrimEnd(' ', '\0');

        public long Number(int column) => IsNull(column) ? 0 : long.Parse(Text(column)!);

        public void Dispose()
        {
            if (_handle != 0)
            {
                var status = stackalloc nint[Isc.StatusLength];
                fixed (uint* handle = &_handle) Isc.isc_dsql_free_statement(status, handle, 2);
                _handle = 0;
            }
            NativeMemory.Free(_row);
            _row = null;
            NativeMemory.Free(_sqlda);
            GC.SuppressFinalize(this);
        }
    }

    internal readonly record struct Column(SqlType Type, short Scale, short SubType, int Length, int Offset);
}

internal enum SqlType : short
{
    Text = 452, Varying = 448, Short = 500, Long = 496, Float = 482, Double = 480, DFloat = 530, Timestamp = 510,
    Blob = 520, Array = 540, Quad = 550, Time = 560, Date = 570, Int64 = 580, TimestampTzEx = 32748, TimeTzEx = 32750,
    Int128 = 32752, TimestampTz = 32754, TimeTz = 32756, Dec16 = 32760, Dec34 = 32762, Boolean = 32764, Null = 32766,
}
