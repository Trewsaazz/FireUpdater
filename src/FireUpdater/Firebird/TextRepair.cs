using System.Text;

namespace FireUpdater.Firebird;

/// <summary>Character sets by their Firebird names, and text whose character set is not what it claims to be.</summary>
internal static class TextRepair
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>Single-byte and Asian sets a pre-2.1 client could have typed names and code in.</summary>
    private static readonly Dictionary<string, int> CodePages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WIN1250"] = 1250, ["WIN1251"] = 1251, ["WIN1252"] = 1252, ["WIN1253"] = 1253, ["WIN1254"] = 1254,
        ["WIN1255"] = 1255, ["WIN1256"] = 1256, ["WIN1257"] = 1257, ["WIN1258"] = 1258,
        ["ISO8859_1"] = 28591, ["ISO8859_2"] = 28592, ["ISO8859_3"] = 28593, ["ISO8859_4"] = 28594, ["ISO8859_5"] = 28595,
        ["ISO8859_6"] = 28596, ["ISO8859_7"] = 28597, ["ISO8859_8"] = 28598, ["ISO8859_9"] = 28599,
        ["ISO8859_13"] = 28603, ["DOS437"] = 437, ["DOS737"] = 737, ["DOS775"] = 775, ["DOS850"] = 850, ["DOS852"] = 852,
        ["DOS857"] = 857, ["DOS858"] = 858, ["DOS860"] = 860, ["DOS861"] = 861, ["DOS862"] = 862, ["DOS863"] = 863,
        ["DOS864"] = 864, ["DOS865"] = 865, ["DOS866"] = 866, ["DOS869"] = 869, ["KOI8R"] = 20866, ["KOI8U"] = 21866,
        ["SJIS_0208"] = 932, ["EUCJ_0208"] = 51932, ["KSC_5601"] = 949, ["GB_2312"] = 936, ["BIG_5"] = 950, ["TIS620"] = 874,
    };

    static TextRepair() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static IReadOnlyCollection<string> Charsets => CodePages.Keys;

    /// <summary>The encoding for a Firebird character set name, or null when the name is unknown.</summary>
    public static Encoding? ForCharset(string name) =>
        CodePages.TryGetValue(name, out var page) ? Encoding.GetEncoding(page, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("\uFFFD")) : null;

    /// <summary>False when some byte means nothing in the character set, so that the text would be damaged for good.</summary>
    public static bool TryDecode(Encoding encoding, ReadOnlySpan<byte> bytes, out string text)
    {
        text = encoding.GetString(bytes);
        // Windows gives undefined bytes a place in the private area instead of failing. The Asian sets use most of that
        // area for real characters.
        var firstUndefined = encoding.IsSingleByte ? '\uF700' : '\uF8F0';
        return !text.AsSpan().ContainsAnyInRange(firstUndefined, '\uF8FF') && !text.Contains('\uFFFD');
    }

    public static bool IsValidUtf8(ReadOnlySpan<byte> bytes) => System.Text.Unicode.Utf8.IsValid(bytes);

    /// <summary>UTF-8 when it is valid, else the Windows code page. For messages, never for comparing data.</summary>
    public static string Lenient(ReadOnlySpan<byte> bytes) =>
        IsValidUtf8(bytes) ? StrictUtf8.GetString(bytes) : Encoding.GetEncoding(1252).GetString(bytes);
}
