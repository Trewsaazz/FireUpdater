using System.Text;

namespace FireUpdater.Upgrading;

/// <summary>
/// The functions of ib_udf and fbudf, the libraries every old Firebird came with. Firebird 4.0 dropped them and ships a
/// script that puts others in their place, but those give other answers: NULL for NULL, where the libraries gave 0 or empty
/// text, and 1 for ROUND(0.4999). So the functions are written here again, and give what they always gave.
/// </summary>
internal static class LegacyFunctions
{
    private const string ScriptCondition = "RDB$MODULE_NAME is not null";

    public static bool IsStandard(ExternalFunction function) =>
        Path.GetFileNameWithoutExtension(function.Module.Replace('/', '\\')).ToLowerInvariant() is "ib_udf" or "fbudf";

    /// <summary>
    /// Firebird's script goes by function name alone, so it would also replace another vendor's function that has the
    /// same name. This version only touches functions from the standard libraries.
    /// </summary>
    public static string Script(Engine target, IEnumerable<ExternalFunction> standard)
    {
        var script = File.ReadAllText(Path.Combine(target.Folder, "misc", "upgrade", "v4.0", "udf_replace.sql"));
        if (!script.Contains(ScriptCondition, StringComparison.Ordinal)) throw new InvalidOperationException("udf_replace.sql changed; its conditions are not where they were.");
        var modules = string.Join(", ", standard.Select(function => Sql.Text(function.Module)).Distinct());
        // It is hardly used: it cuts texts to 255 characters, and rounds and cuts off amounts in another way than the library.
        var others = string.Join(", ", standard.Where(function => Replacement(function) is not null).Select(function => Sql.Text(function.Name)).Prepend("''"));
        return script.Replace(ScriptCondition, $"RDB$MODULE_NAME in ({modules}) and RDB$FUNCTION_NAME not in ({others})", StringComparison.Ordinal);
    }

    /// <summary>The names the script knows.</summary>
    public static HashSet<string> Replaceable(Engine target) =>
        System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(target.Folder, "misc", "upgrade", "v4.0", "udf_replace.sql")), @"RDB\$FUNCTION_NAME = '(\w+)'")
            .Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    public static bool CanReplace(ExternalFunction function, Engine target) =>
        IsStandard(function) && (Replaceable(target).Contains(function.Name) || IsBuiltIn(function) || Replacement(function) is not null);

    /// <summary>Those whose code will not be there after the upgrade.</summary>
    public static List<ExternalFunction> WithoutReplacement(IEnumerable<ExternalFunction> functions, Engine target) =>
        functions.Where(function => !IsStandard(function) || target.IsAtLeast(Engine.V40) && !CanReplace(function, target)).ToList();

    /// <summary>
    /// Functions that Firebird's script leaves out and whose built-in namesake gives the same result in the same type.
    /// Stored code is pointed at the built-in one (see <see cref="CallBuiltIns"/>), and the old declaration goes.
    /// </summary>
    private static readonly HashSet<string> BuiltIns = new(StringComparer.Ordinal)
        { "ACOS", "ASIN", "ATAN", "ATAN2", "BIN_AND", "BIN_OR", "BIN_XOR", "COS", "COSH", "COT", "LN", "LOG", "LOG10", "RAND", "SIN", "SINH", "SQRT", "TAN", "TANH" };

    public static bool IsBuiltIn(ExternalFunction function) =>
        BuiltIns.Contains(function.Name) && function.EntryPoint.Equals(EntryPrefix + function.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>No SQL can put 0 in the place of NULL for these, because the built-in function is called directly, or by Firebird's script.</summary>
    public static bool GivesNullForNull(ExternalFunction function) =>
        Replacement(function) is null && function.Arguments.Exists(argument => argument.Position > 0 && argument.Position != function.ReturnPosition);

    /// <summary>
    /// Changes calls to a declared function into calls to the built-in one of that name, in a backup on its way. In compiled
    /// code only the byte before the name differs. Nothing else can do this: SQL has no way to name the built-in
    /// function while the old one is declared, and the old one cannot be dropped while code calls it.
    /// </summary>
    /// <remarks>
    /// A row that happens to hold these bytes would change too. The comparison at the end would report it.
    /// </remarks>
    public static async Task CallBuiltIns(Stream backup, Stream restore, IEnumerable<ExternalFunction> functions)
    {
        // The number of arguments follows the name. It makes a match by chance even less likely.
        var calls = functions.Select(function => (byte[])[DeclaredFunction, (byte)function.Name.Length, .. Encoding.ASCII.GetBytes(function.Name), (byte)function.Arguments.Count(argument => argument.Position > 0)]).ToList();
        var overlap = calls.Count == 0 ? 0 : calls.Max(call => call.Length) - 1;
        var buffer = new byte[1 << 20];
        var kept = 0;
        while (await backup.ReadAsync(buffer.AsMemory(kept)) is > 0 and var read)
        {
            var length = kept + read;
            foreach (var call in calls)
                for (int at = 0, found; (found = buffer.AsSpan(at, length - at).IndexOf(call)) >= 0; at += found + call.Length)
                    buffer[at + found] = BuiltInFunction;
            // A call can begin here and end in what comes next.
            kept = Math.Min(overlap, length);
            await restore.WriteAsync(buffer.AsMemory(0, length - kept));
            buffer.AsSpan(length - kept, kept).CopyTo(buffer);
        }
        await restore.WriteAsync(buffer.AsMemory(0, kept));
    }

    /// <summary>
    /// Compiled code as it was before <see cref="CallBuiltIns"/>, so that an upgrade that changed only those calls compares
    /// as equal.
    /// </summary>
    public static byte[] WithDeclaredCalls(byte[] code)
    {
        for (var at = 0; code.AsSpan(at).IndexOf(BuiltInFunction) is >= 0 and var found; at += found + 1)
        {
            var name = code.AsSpan(at + found + 1);
            if (name.Length > 1 && name.Length > name[0] && BuiltIns.Contains(Encoding.Latin1.GetString(name.Slice(1, name[0])))) code[at + found] = DeclaredFunction;
        }
        return code;
    }

    /// <summary>blr_function and blr_sys_function in Firebird's blr.h.</summary>
    private const byte DeclaredFunction = 100, BuiltInFunction = 186;

    private const string EntryPrefix = "IB_UDF_";

    /// <summary>The bytes 1 to 255, to turn a code into a character and back.</summary>
    private static readonly string AllBytes = $"x'{Convert.ToHexString(Enumerable.Range(1, 255).Select(i => (byte)i).ToArray())}'";

    /// <summary>
    /// What each function of ib_udf does, by its name in the library, because a database can give it another name.
    /// Follows examples/udf/ib_udf.cpp of Firebird 2.5, which works with bytes: p1 is the first argument, and s1 the bytes
    /// of it when it is text. A text of blanks equals an empty one in SQL, so only lengths are compared. None calls a
    /// built-in function that has a name from that library, except those in <see cref="BuiltIns"/>: it could call itself.
    /// </summary>
    private static readonly Dictionary<string, string> Bodies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["abs"] = "begin return case when p1 < 0 then -p1 else p1 end; end",
        ["ceiling"] = "begin return trunc(p1) + case when trunc(p1) < p1 then 1 else 0 end; end", // CEIL and CEILING can both be its names, and would call each other
        ["floor"] = "begin return -ceil(-p1); end",
        ["frac"] = "begin return case when p1 > 0 then p1 + ceil(-p1) else p1 - ceil(p1) end; end",
        ["sign"] = "begin return case when p1 > 0 then 1 when p1 < 0 then -1 when p1 = 0 then 0 end; end",
        ["mod"] = "begin return p1 - p1 / p2 * p2; end", // whole numbers, so the division drops the remainder
        ["div"] = "begin return p1 / p2; end",
        ["pi"] = "begin return cast(884279719003555 as double precision) / 281474976710656; end", // exact; Firebird reads 3.14159... one bit off
        ["ascii_char"] = $"declare code integer; begin code = p1 - p1 / 256 * 256; if (code < 0) then code = code + 256; return case when code = 0 then '' else cast(substring({AllBytes} from code for 1) as {{returns}}) end; end", // a zero byte ended the old library's text
        ["ascii_val"] = $"declare code integer; begin if (p1 is null) then return 0; if (octet_length(s1) = 0) then return {{empty}}; code = position(substring(s1 from 1 for 1), {AllBytes}); return case when code > 127 then code - 256 else code end; end", // it used signed bytes
        ["lower"] = "begin return lower(cast(s1 as varchar({bytes1}) character set none)); end", // only A to Z, like the library
        ["lpad"] = "declare pad varchar({bytes0}) character set octets = ''; begin if (p2 < 0) then return null; while (octet_length(s3) > 0 and octet_length(pad) + octet_length(s1) < p2) do pad = pad || substring(s3 from 1 for p2 - octet_length(s1) - octet_length(pad)); return pad || substring(s1 from 1 for p2); end",
        ["rpad"] = "declare padded varchar({bytes0}) character set octets; begin if (p2 < 0) then return null; padded = substring(s1 from 1 for p2); while (octet_length(s3) > 0 and octet_length(padded) < p2) do padded = padded || substring(s3 from 1 for p2 - octet_length(padded)); return padded; end",
        ["ltrim"] = "begin return trim(leading ' ' from s1); end",
        ["rtrim"] = "begin return trim(trailing ' ' from s1); end",
        ["strlen"] = "begin return octet_length(s1); end",
        ["substr"] = "begin return case when p2 > p3 or p2 < 1 or p3 < 1 then '' else substring(s1 from p2 for p3 - p2 + 1) end; end",
        ["substrlen"] = "begin return case when p2 < 1 or p3 < 1 then '' else substring(s1 from p2 for p3) end; end",
        ["srand"] = "begin return rand(); end",
        ["atan2"] = "begin return case when p1 = 0 and p2 = 0 then 0 else atan2(p1, p2) end; end", ["log"] = "begin return case when p1 = 0 and p2 > 0 then 0 else log(p1, p2) end; end",
        ["bin_and"] = "begin return bin_and(p1, p2); end", ["bin_or"] = "begin return bin_or(p1, p2); end", ["bin_xor"] = "begin return bin_xor(p1, p2); end",
        ["acos"] = "begin return acos(p1); end", ["asin"] = "begin return asin(p1); end", ["atan"] = "begin return atan(p1); end",
        ["cos"] = "begin return cos(p1); end", ["cosh"] = "begin return cosh(p1); end", ["cot"] = "begin return cot(p1); end",
        ["ln"] = "begin return ln(p1); end", ["log10"] = "begin return log10(p1); end", ["rand"] = "begin return rand(); end",
        ["sin"] = "begin return sin(p1); end", ["sinh"] = "begin return sinh(p1); end", ["sqrt"] = "begin return sqrt(p1); end",
        ["tan"] = "begin return tan(p1); end", ["tanh"] = "begin return tanh(p1); end",
    };

    /// <summary>
    /// The same for fbudf, after examples/udf/fbudf.cpp. Its own way of rounding is kept: a half always goes up, and what
    /// is cut off goes down. Adding months or years drops the fraction of the second, and a leap day becomes 1 March.
    /// The names of days depend on the language of the server, so those functions are left to Firebird's script.
    /// </summary>
    private static readonly Dictionary<string, string> OtherBodies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["idNvl"] = "begin return coalesce(p1, p2); end",
        ["sNvl"] = "begin return coalesce(p1, p2); end",
        ["iNullIf"] = "begin return case when p1 = p2 or p2 is null then null else p1 end; end",
        ["dNullIf"] = "begin return case when p1 = p2 or p2 is null then null else p1 end; end",
        ["sNullIf"] = "begin return case when p2 is null or octet_length(s1) = octet_length(s2) and s1 = s2 then null else p1 end; end",
        ["right"] = "begin return case when p2 < 0 then null when octet_length(s1) <= p2 then s1 else substring(s1 from octet_length(s1) - p2 + 1) end; end",
        ["addDay"] = "begin return dateadd(p2 day to p1); end",
        ["addDay2"] = "begin return dateadd(p2 day to p1); end",
        ["addWeek"] = "begin return dateadd(p2 week to p1); end",
        ["addMonth"] = $"declare d1 date; declare days integer; begin d1 = dateadd(p2 month to {MonthOf}); days = extract(day from dateadd(-1 day to dateadd(1 month to d1))); return dateadd({SecondsOf} second to cast(dateadd(minvalue(extract(day from p1), days) - 1 day to d1) as timestamp)); end",
        ["addYear"] = $"begin return dateadd({SecondsOf} second to cast(dateadd(extract(day from p1) - 1 day to dateadd(p2 year to {MonthOf})) as timestamp)); end",
        ["addMilliSecond"] = "begin return dateadd(p2 millisecond to p1); end",
        ["addSecond"] = "begin return dateadd(p2 second to p1); end",
        ["addMinute"] = "begin return dateadd(p2 minute to p1); end",
        ["addHour"] = "begin return dateadd(p2 hour to p1); end",
        ["isLeapYear"] = "declare y integer; begin y = extract(year from p1); return case when y - y / 4 * 4 = 0 and y - y / 100 * 100 <> 0 or y - y / 400 * 400 = 0 then 1 else 0 end; end",
        ["fbtruncate"] = "begin return -ceil(-p1); end",
        ["fbround"] = "begin return -ceil(-(p1 + 0.5)); end",
        ["power"] = "begin if (p1 = 0 and p2 < 0) then return null; if (p1 < 0 and p2 = ceil(p2)) then return power(-p1, p2) * case when p2 / 2 = ceil(p2 / 2) then 1 else -1 end; return power(p1, p2); end",
        ["string2blob"] = "begin return s1; end",
    };

    private const string MonthOf = "dateadd(1 - extract(day from p1) day to cast(p1 as date))", SecondsOf = "datediff(second from cast(cast(p1 as date) as timestamp) to p1)";

    /// <summary>SQL that turns a function into one written in SQL, or null when only Firebird's script does it, or nothing can.</summary>
    public static string? Replacement(ExternalFunction function)
    {
        if (IsBuiltIn(function)) return null;
        var isOurs = function.EntryPoint.StartsWith(EntryPrefix, StringComparison.OrdinalIgnoreCase);
        if (!(isOurs ? Bodies.TryGetValue(function.EntryPoint[EntryPrefix.Length..], out var body) : OtherBodies.TryGetValue(function.EntryPoint, out body))) return null;
        if (function.Name == "POWER") return null; // it would call itself, for ever

        // The library writes its answer into one of the arguments, or returns it (0).
        var result = function.Arguments.Find(argument => argument.Position == function.ReturnPosition);
        var arguments = function.Arguments.Where(argument => argument.Position > 0 && argument != result).OrderBy(argument => argument.Position).ToList();
        if (result is null || TypeOfResult(result) is not { } returns || arguments.Exists(argument => TypeOf(argument) is null)) return null;

        // An empty CHAR(1) reaches a library as a blank.
        body = body.Replace("{returns}", returns, StringComparison.Ordinal).Replace("{empty}", arguments.FirstOrDefault()?.Type == 14 ? "32" : "0", StringComparison.Ordinal)
            .Replace("{bytes0}", Bytes(result).ToString(), StringComparison.Ordinal);
        var (parameters, declarations, preparations) = (new List<string>(), "", "");
        foreach (var (argument, i) in arguments.Select((argument, i) => (argument, i + 1)))
        {
            body = body.Replace($"{{bytes{i}}}", Bytes(argument).ToString(), StringComparison.Ordinal);
            parameters.Add($"p{i} {TypeOf(argument)}");
            if (argument.KeepsNull) preparations += $"if (p{i} is null) then return null; ";
            if (IsText(argument))
            {
                declarations += $"declare s{i} varchar({Bytes(argument)}) character set octets; ";
                preparations += argument.IsDescribed ? $"s{i} = p{i}; " : $"s{i} = coalesce(p{i}, ''); ";
            }
            // A date of nothing but zeros.
            else if (!argument.IsDescribed) preparations += $"p{i} = coalesce(p{i}, {argument.Type switch { 12 => "date '1858-11-17'", 35 => "timestamp '1858-11-17 00:00'", _ => "0" }}); ";
        }
        var begin = body.IndexOf("begin ", StringComparison.Ordinal) + "begin ".Length;
        return $"alter function {Sql.Quote(function.Name)}{(parameters.Count == 0 ? "" : $" ({string.Join(", ", parameters)})")} returns {returns} as {declarations}{body[..begin]}{preparations}{body[begin..]}";
    }

    private static bool IsText(FunctionArgument argument) => argument.Type is 14 or 37 or 40;

    private static int Bytes(FunctionArgument argument) => Characters(argument) * argument.BytesPerCharacter;

    private static int Characters(FunctionArgument argument) =>
        argument is { IsDescribed: true } ? 32764 / argument.BytesPerCharacter : Math.Clamp(argument.Length, 1, 32764 / argument.BytesPerCharacter);

    /// <summary>What a function takes. By descriptor it was given any number of digits, whatever its declaration said.</summary>
    private static string? TypeOf(FunctionArgument argument) =>
        argument.Type is 7 or 8 or 16 ? argument.IsDescribed ? "numeric(38, 18)" : argument.Scale == 0 ? TypeOfResult(argument) : null
        : IsText(argument) ? $"varchar({Characters(argument)}){Charset(argument)}"
        : TypeOfResult(argument);

    /// <summary>What it returns is what its declaration says, because sums are calculated with as many digits.</summary>
    private static string? TypeOfResult(FunctionArgument argument) => argument.Type switch
    {
        7 => argument.Scale == 0 ? "smallint" : $"numeric(4, {-argument.Scale})",
        8 => argument.Scale == 0 ? "integer" : $"numeric(9, {-argument.Scale})",
        16 => argument.Scale == 0 ? "bigint" : $"numeric(18, {-argument.Scale})",
        10 => "float",
        12 => "date",
        27 => "double precision",
        35 => "timestamp",
        261 => "blob",
        _ when IsText(argument) => $"varchar({Math.Clamp(argument.Length, 1, 32764 / argument.BytesPerCharacter)}){Charset(argument)}",
        _ => null,
    };

    private static string Charset(FunctionArgument argument) => argument.Charset is null ? "" : $" character set {argument.Charset}";
}
