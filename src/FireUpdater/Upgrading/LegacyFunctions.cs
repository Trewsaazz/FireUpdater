using System.Text;

namespace FireUpdater.Upgrading;

/// <summary>
/// The functions of ib_udf and fbudf, the libraries every old Firebird came with. Firebird 4.0 dropped them and ships a
/// script that puts built-in versions in their place. Those return NULL for NULL, where the libraries returned 0 or empty text.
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
        return script.Replace(ScriptCondition, $"RDB$MODULE_NAME in ({modules})", StringComparison.Ordinal);
    }

    /// <summary>The names the script knows.</summary>
    public static HashSet<string> Replaceable(Engine target) =>
        System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(target.Folder, "misc", "upgrade", "v4.0", "udf_replace.sql")), @"RDB\$FUNCTION_NAME = '(\w+)'")
            .Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    public static bool CanReplace(ExternalFunction function, Engine target) =>
        IsStandard(function) && (Replaceable(target).Contains(function.Name) || IsBuiltIn(function) || Replacement(function, target) is not null);

    /// <summary>
    /// Functions that Firebird's script leaves out and whose built-in namesake gives the same result in the same type.
    /// Stored code is pointed at the built-in one (see <see cref="CallBuiltIns"/>), and the old declaration goes.
    /// </summary>
    private static readonly HashSet<string> BuiltIns = new(StringComparer.Ordinal)
        { "ACOS", "ASIN", "ATAN", "ATAN2", "BIN_AND", "BIN_OR", "BIN_XOR", "COS", "COSH", "COT", "LN", "LOG", "LOG10", "RAND", "SIN", "SINH", "SQRT", "TAN", "TANH" };

    public static bool IsBuiltIn(ExternalFunction function) =>
        BuiltIns.Contains(function.Name) && function.EntryPoint.Equals(EntryPrefix + function.Name, StringComparison.OrdinalIgnoreCase);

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
    /// Follows examples/udf/ib_udf.cpp of Firebird 2.5. None calls a built-in function that has a name from that
    /// library, except those in <see cref="BuiltIns"/>: it could call itself.
    /// </summary>
    private static readonly Dictionary<string, string> Bodies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["abs"] = "begin return case when p1 < 0 then -p1 else p1 end; end",
        ["ceiling"] = "begin return ceil(p1); end",
        ["floor"] = "begin return -ceil(-p1); end",
        ["frac"] = "begin return case when p1 > 0 then p1 + ceil(-p1) else p1 - ceil(p1) end; end",
        ["sign"] = "begin return case when p1 > 0 then 1 when p1 < 0 then -1 when p1 = 0 then 0 end; end",
        ["mod"] = "begin return p1 - p1 / p2 * p2; end", // whole numbers, so the division drops the remainder
        ["div"] = "begin return p1 / p2; end",
        ["pi"] = "begin return cast(884279719003555 as double precision) / 281474976710656; end", // exact; Firebird reads 3.14159... one bit off
        ["ascii_char"] = $"begin return case when p1 = 0 then '' else cast(substring({AllBytes} from p1 for 1) as {{returns}}) end; end", // a zero byte ended the old library's text
        ["ascii_val"] = $"declare code integer; begin code = position(cast(substring(p1 from 1 for 1) as varchar(4) character set octets), {AllBytes}); return case when code > 127 then code - 256 else code end; end", // it used signed bytes
        ["lower"] = "begin return lower(cast(p1 as varchar({length}) character set none)); end", // only A to Z, like the library
        ["lpad"] = "declare pad {returns} = ''; begin if (p2 < 0) then return null; while (p3 <> '' and char_length(pad) + char_length(p1) < p2) do pad = pad || p3; return left(pad, maxvalue(p2 - char_length(p1), 0)) || left(p1, p2); end",
        ["rpad"] = "declare padded {returns}; begin if (p2 < 0) then return null; padded = left(p1, p2); while (p3 <> '' and char_length(padded) < p2) do padded = padded || left(p3, p2 - char_length(padded)); return padded; end",
        ["ltrim"] = "begin return trim(leading from p1); end",
        ["rtrim"] = "begin return trim(trailing from p1); end",
        ["strlen"] = "begin return octet_length(p1); end",
        ["substr"] = "begin return case when p2 > p3 or p2 < 1 or p3 < 1 then '' else substring(p1 from p2 for p3 - p2 + 1) end; end",
        ["substrlen"] = "begin return case when p2 < 1 or p3 < 1 then '' else substring(p1 from p2 for p3) end; end",
        ["srand"] = "begin return rand(); end",
        ["atan2"] = "begin return atan2(p1, p2); end", ["log"] = "begin return log(p1, p2); end",
        ["bin_and"] = "begin return bin_and(p1, p2); end", ["bin_or"] = "begin return bin_or(p1, p2); end", ["bin_xor"] = "begin return bin_xor(p1, p2); end",
        ["acos"] = "begin return acos(p1); end", ["asin"] = "begin return asin(p1); end", ["atan"] = "begin return atan(p1); end",
        ["cos"] = "begin return cos(p1); end", ["cosh"] = "begin return cosh(p1); end", ["cot"] = "begin return cot(p1); end",
        ["ln"] = "begin return ln(p1); end", ["log10"] = "begin return log10(p1); end", ["rand"] = "begin return rand(); end",
        ["sin"] = "begin return sin(p1); end", ["sinh"] = "begin return sinh(p1); end", ["sqrt"] = "begin return sqrt(p1); end",
        ["tan"] = "begin return tan(p1); end", ["tanh"] = "begin return tanh(p1); end",
    };

    /// <summary>SQL that turns a function into one written in SQL, or null when Firebird's script does it, or nothing can.</summary>
    public static string? Replacement(ExternalFunction function, Engine target)
    {
        if (Replaceable(target).Contains(function.Name) || IsBuiltIn(function) || function.ReturnPosition != 0) return null;
        if (!function.EntryPoint.StartsWith(EntryPrefix, StringComparison.OrdinalIgnoreCase) || !Bodies.TryGetValue(function.EntryPoint[EntryPrefix.Length..], out var body)) return null;
        var types = function.Arguments.ToDictionary(argument => argument.Position, SqlType);
        if (types.Values.Contains(null) || !types.TryGetValue(0, out var returns)) return null;
        var parameters = string.Join(", ", types.Where(type => type.Key > 0).OrderBy(type => type.Key).Select(type => $"p{type.Key} {type.Value}"));
        body = body.Replace("{length}", Characters(function.Arguments[0]).ToString(), StringComparison.Ordinal).Replace("{returns}", returns, StringComparison.Ordinal);
        return $"alter function {Sql.Quote(function.Name)}{(parameters == "" ? "" : $" ({parameters})")} returns {returns} as {body}";
    }

    private static int Characters(FunctionArgument argument) => Math.Clamp(argument.Length, 1, 32764 / argument.BytesPerCharacter);

    private static string? SqlType(FunctionArgument argument) => argument.Type switch
    {
        7 when argument.Scale == 0 => "smallint",
        8 when argument.Scale == 0 => "integer",
        16 when argument.Scale == 0 => "bigint",
        10 => "float",
        27 => "double precision",
        14 or 37 or 40 => $"varchar({Characters(argument)}){(argument.Charset is null ? "" : $" character set {argument.Charset}")}",
        _ => null,
    };
}
