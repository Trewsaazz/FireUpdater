namespace FireUpdater.Workers;

internal enum WorkerTask { Fingerprint, Identify, ServerVersion, Compile, ReservedNames, Rows, Execute, Users, RepairNames }

/// <summary>What a worker process is asked to do. Sent over its standard input, so passwords stay off command lines.</summary>
internal sealed record WorkerRequest(WorkerTask Task, string Engine, string Database, string? User = null, string? Password = null)
{
    /// <summary>The character set names and code were typed in, when the system tables hold something other than UTF-8.</summary>
    public string? NameCharset { get; init; }

    /// <summary>
    /// Read only names that are not valid UTF-8 as <see cref="NameCharset"/>, as <see cref="NameRepair"/> does. Without
    /// this all are, as gbak does.
    /// </summary>
    public bool OnlyWrongNames { get; init; }

    /// <summary>The same for UNICODE_FSS columns.</summary>
    public string? DataCharset { get; init; }

    public int Threads { get; init; } = 1;
    public bool PerColumn { get; init; }
    public bool StructureOnly { get; init; }
    public List<string>? OnlyTables { get; init; }

    /// <summary>Statements for Execute, one query for Rows, names for ReservedNames.</summary>
    public List<string> Lines { get; init; } = [];
}

/// <summary>One line of a worker's output: progress, or the one final result or error.</summary>
internal sealed record WorkerMessage(string? Step = null, long Rows = 0, System.Text.Json.JsonElement? Result = null, string? Error = null, int Code = 0, string? Advice = null);

internal sealed record Identity(string EngineVersion, int Connections, List<string> OtherUsers);

internal sealed record CompileResult(List<CompileError> Errors, int Checked, int Hidden);

internal sealed record CompileError(string Item, string Message);

internal sealed record DatabaseUser(string Name, string? First, string? Middle, string? Last, bool Admin, string? LegacyHash, string? SrpVerifier, string? SrpSalt, bool Active);
