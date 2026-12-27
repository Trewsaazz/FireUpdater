namespace FireUpdater.Workers;

internal enum WorkerTask { Fingerprint, Identify, ServerVersion, TryToCreate, Compile, ReservedNames, Rows, Execute, Users, ServerUsers, RepairNames, RepairText, RepairColumns, RepairCollations, JoinLetters, SplitLetters, BrokenKeys, BrokenRules }

/// <summary>What a worker process is asked to do. Sent over its standard input, so passwords stay off command lines.</summary>
internal sealed record WorkerRequest(WorkerTask Task, string Engine, string Database, string? User = null, string? Password = null)
{
    /// <summary>The character set names and code were typed in, when the system tables hold something other than UTF-8.</summary>
    public string? NameCharset { get; init; }

    /// <summary>The same for the text in tables.</summary>
    public string? DataCharset { get; init; }

    /// <summary>
    /// Read only what is not valid UTF-8 in those character sets, as the repairs of a working copy do. Without this all
    /// names and all UNICODE_FSS columns are, as gbak does.
    /// </summary>
    public bool OnlyWrongText { get; init; }

    public int Threads { get; init; } = 1;
    public bool PerColumn { get; init; }
    public bool StructureOnly { get; init; }

    /// <summary>Also opens the views. Only for a database that cannot be written to, because a view can run any code.</summary>
    public bool Views { get; init; }
    public List<string>? OnlyTables { get; init; }

    /// <summary>Statements for Execute, queries for Rows, names for ReservedNames, a table and its columns with a <see cref="Separator"/> between for the tasks that change text.</summary>
    public List<string> Lines { get; init; } = [];

    /// <summary>The only character that no name has.</summary>
    public const char Separator = '\0';
}

/// <summary>One line of a worker's output: progress, or the one final result or error.</summary>
internal sealed record WorkerMessage(string? Step = null, long Rows = 0, System.Text.Json.JsonElement? Result = null, string? Error = null, int Code = 0, string? Advice = null);

internal sealed record Identity(string EngineVersion, int Connections, List<string> OtherUsers);

/// <param name="Parent">The table a foreign key points to, or null for a key that must be unique.</param>
/// <param name="Values">The first values that break it, with the number of rows.</param>
internal sealed record BrokenKey(string Table, List<string> Columns, string? Parent, List<string> Values);

/// <param name="Rule">The text of a CHECK, of the table itself or of the domain of a column.</param>
/// <param name="Rows">The first rows that break it by their primary key, and how many there are.</param>
/// <param name="Reason">Why the rows could not be found, when the engine does not take the rule on its own.</param>
internal sealed record BrokenRule(string Table, string Rule, List<string> Rows, string? Reason = null);

/// <param name="Hidden">Code without its source.</param>
/// <param name="TimeText">Code that makes text out of the current time.</param>
internal sealed record CompileResult(List<CompileError> Errors, List<string> Hidden, List<string> TimeText);

internal sealed record CompileError(string Item, string Message);

internal sealed record DatabaseUser(string Name, string? First, string? Middle, string? Last, bool Admin, string? LegacyHash, string? SrpVerifier, string? SrpSalt, bool Active)
{
    public string? Comment { get; init; }

    /// <summary>What an administrator noted about the account, by name.</summary>
    public Dictionary<string, string> Attributes { get; init; } = [];
}

/// <param name="Others">SQL for what a server knows besides accounts: who may create databases, and mappings.</param>
internal sealed record Accounts(List<DatabaseUser> Users, List<string> Others);
