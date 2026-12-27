using System.Runtime.InteropServices;

namespace FireUpdater.Firebird;

/// <summary>
/// Firebird's classic C API, which every version from 2.0 to 5.0 has. It hands column values over as the raw bytes
/// the engine stores, which is what a byte-for-byte comparison needs.
/// </summary>
/// <remarks>One engine per process: <see cref="Load"/> may be called once, and only worker processes call it.</remarks>
internal static unsafe partial class Isc
{
    private const string Library = "firebird-engine";

    public const int StatusLength = 20;
    public const int EndOfRows = 100;
    public const int SegmentPartial = 335544366;
    public const int SegmentsEnd = 335544367;

    private static nint _library;

    /// <summary>Loads the client library of the engine in <paramref name="directory"/> for this process.</summary>
    public static void Load(string directory)
    {
        if (_library != 0) throw new InvalidOperationException("This process already uses a Firebird engine.");
        // Plugins look for the C++ runtime and ICU in the DLL search path, not next to the client library.
        if (!SetDllDirectory(directory)) throw new InvalidOperationException($"Cannot use {directory}.");
        _library = NativeLibrary.Load(Path.Combine(directory, "fbclient.dll"));
        NativeLibrary.SetDllImportResolver(typeof(Isc).Assembly, (name, _, _) => name == Library ? _library : 0);
    }

    /// <summary>
    /// Lets the engine remove its files from the folder that all Firebird programs share, while its threads still run:
    /// at the end of the process they are gone already, and 2.5 waits three seconds for one of them.
    /// </summary>
    public static void Unload()
    {
        if (_library == 0) return;
        fb_shutdown(1000, -7); // fb_shutrsn_exit_called
        NativeLibrary.Free(_library);
    }

    [LibraryImport(Library)]
    private static partial int fb_shutdown(uint timeout, int reason);

    [LibraryImport("kernel32", EntryPoint = "SetDllDirectoryW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDllDirectory(string path);

    [LibraryImport(Library)]
    public static partial nint isc_attach_database(nint* status, short nameLength, byte* name, uint* db, short dpbLength, byte* dpb);

    [LibraryImport(Library)]
    public static partial nint isc_create_database(nint* status, ushort nameLength, byte* name, uint* db, ushort dpbLength, byte* dpb, ushort type);

    [LibraryImport(Library)]
    public static partial nint isc_drop_database(nint* status, uint* db);

    [LibraryImport(Library)]
    public static partial nint isc_detach_database(nint* status, uint* db);

    [LibraryImport(Library)]
    public static partial nint fb_cancel_operation(nint* status, uint* db, ushort option);

    [LibraryImport(Library)]
    public static partial nint isc_database_info(nint* status, uint* db, short itemLength, byte* items, short bufferLength, byte* buffer);

    [LibraryImport(Library)]
    public static partial nint isc_start_multiple(nint* status, uint* transaction, short count, TransactionBlock* blocks);

    [LibraryImport(Library)]
    public static partial nint isc_commit_transaction(nint* status, uint* transaction);

    [LibraryImport(Library)]
    public static partial nint isc_rollback_transaction(nint* status, uint* transaction);

    [LibraryImport(Library)]
    public static partial nint isc_dsql_allocate_statement(nint* status, uint* db, uint* statement);

    [LibraryImport(Library)]
    public static partial nint isc_dsql_prepare(nint* status, uint* transaction, uint* statement, ushort length, byte* sql, ushort dialect, byte* sqlda);

    [LibraryImport(Library)]
    public static partial nint isc_dsql_describe(nint* status, uint* statement, ushort version, byte* sqlda);

    [LibraryImport(Library)]
    public static partial nint isc_dsql_execute(nint* status, uint* transaction, uint* statement, ushort version, byte* sqlda);

    [LibraryImport(Library)]
    public static partial nint isc_dsql_fetch(nint* status, uint* statement, ushort version, byte* sqlda);

    [LibraryImport(Library)]
    public static partial nint isc_dsql_free_statement(nint* status, uint* statement, ushort option);

    [LibraryImport(Library)]
    public static partial nint isc_open_blob2(nint* status, uint* db, uint* transaction, uint* blob, long* id, ushort bpbLength, byte* bpb);

    [LibraryImport(Library)]
    public static partial nint isc_create_blob2(nint* status, uint* db, uint* transaction, uint* blob, long* id, ushort bpbLength, byte* bpb);

    [LibraryImport(Library)]
    public static partial nint isc_put_segment(nint* status, uint* blob, ushort length, byte* buffer);

    [LibraryImport(Library)]
    public static partial nint isc_get_segment(nint* status, uint* blob, ushort* length, ushort bufferLength, byte* buffer);

    [LibraryImport(Library)]
    public static partial nint isc_close_blob(nint* status, uint* blob);

    [LibraryImport(Library)]
    public static partial nint isc_array_lookup_bounds(nint* status, uint* db, uint* transaction, byte* relation, byte* field, byte* descriptor);

    [LibraryImport(Library)]
    public static partial nint isc_array_get_slice(nint* status, uint* db, uint* transaction, long* id, byte* descriptor, byte* slice, int* sliceLength);

    [LibraryImport(Library)]
    public static partial nint isc_service_attach(nint* status, ushort nameLength, byte* name, uint* service, ushort spbLength, byte* spb);

    [LibraryImport(Library)]
    public static partial nint isc_service_query(nint* status, uint* service, uint* reserved, ushort sendLength, byte* send, ushort requestLength, byte* request, ushort bufferLength, byte* buffer);

    [LibraryImport(Library)]
    public static partial nint isc_service_start(nint* status, uint* service, uint* reserved, ushort requestLength, byte* request);

    [LibraryImport(Library)]
    public static partial nint isc_service_detach(nint* status, uint* service);

    [LibraryImport(Library)]
    public static partial int fb_interpret(byte* buffer, uint length, nint** status);

    [StructLayout(LayoutKind.Sequential)]
    public struct TransactionBlock
    {
        public uint* Database;
        public int Length;
        public byte* Parameters;
    }

    /// <summary>The offsets of the 64-bit XSQLDA and XSQLVAR structures.</summary>
    public static class Sqlda
    {
        public const int HeaderSize = 24, Version = 0, Allocated = 16, Used = 18;
        public const int ItemSize = 160, Type = 0, Scale = 2, SubType = 4, Length = 6, Data = 8, Indicator = 16;
    }
}
