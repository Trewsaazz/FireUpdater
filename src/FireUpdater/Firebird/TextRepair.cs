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
        return !text.Any(letter => IsUndefined(encoding, letter));
    }

    /// <summary>The text as a person can judge it: bytes that mean nothing are shown, and not as something invisible.</summary>
    public static string Preview(Encoding encoding, ReadOnlySpan<byte> bytes) =>
        string.Concat(encoding.GetString(bytes).Select(letter => IsUndefined(encoding, letter) ? '\uFFFD' : letter));

    /// <summary>
    /// Windows does not fail on a byte that means nothing. It makes a control character that nobody can type of it, or
    /// gives it a place in the private area, most of which the Asian sets use for real characters.
    /// </summary>
    private static bool IsUndefined(Encoding encoding, char letter) =>
        letter is '\uFFFD' or (>= '\u0080' and <= '\u009F') || letter <= '\uF8FF' && letter >= (encoding.IsSingleByte ? '\uF700' : '\uF8F0');

    /// <summary>
    /// The text with whole letters where it has halves, or null when it has none or is no Unicode at all. Firebird writes a
    /// letter beyond the first 65,536, such as an emoji, as two halves of three bytes when it converts text to UNICODE_FSS.
    /// </summary>
    public static byte[]? JoinHalves(ReadOnlySpan<byte> bytes)
    {
        if (IsValidUtf8(bytes)) return null;
        var result = new List<byte>(bytes.Length);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i + 5 < bytes.Length && bytes[i] == 0xED && bytes[i + 1] is >= 0xA0 and <= 0xAF && bytes[i + 3] == 0xED && bytes[i + 4] is >= 0xB0 and <= 0xBF)
            {
                static char Half(ReadOnlySpan<byte> bytes) => (char)(0xD000 | (bytes[1] & 0x3F) << 6 | bytes[2] & 0x3F);
                result.AddRange(Encoding.UTF8.GetBytes([Half(bytes[i..]), Half(bytes[(i + 3)..])]));
                i += 5;
            }
            else result.Add(bytes[i]);
        }
        return IsValidUtf8(result.ToArray()) ? result.ToArray() : null;
    }

    public static bool IsValidUtf8(ReadOnlySpan<byte> bytes) => System.Text.Unicode.Utf8.IsValid(bytes);

    /// <summary>
    /// False for text that Firebird 4.0 and later refuse in a column of an old Asian character set. The versions before
    /// took almost anything there. Always true for other character sets.
    /// </summary>
    /// <param name="charset">Firebird's number for the character set.</param>
    public static bool IsValidAsian(int charset, ReadOnlySpan<byte> bytes)
    {
        const int sjis = 5, eucj = 6, ksc = 44, big5 = 56, gb2312 = 57;
        if (charset is not (sjis or eucj or ksc or big5 or gb2312)) return true;
        for (var i = 0; i < bytes.Length; i++)
        {
            var first = bytes[i];
            if (first < 0x80 || (charset == sjis && first is >= 0xA0 and <= 0xDF)) continue;
            if (++i == bytes.Length) return false;
            var second = bytes[i];
            var isLetter = charset switch
            {
                sjis => first <= 0xEF && second is >= 0x40 and <= 0xFC,
                eucj => second >= 0x80,
                ksc => second >= 0x41,
                big5 => first is >= 0xA1 and <= 0xFE && second is >= 0x40 and <= 0xFE,
                _ => first is >= 0xA1 and <= 0xFE && second is >= 0xA1 and <= 0xFE,
            };
            if (!isLetter) return false;
        }
        return true;
    }

    /// <summary>UTF-8 when it is valid, else the Windows code page. For messages, never for comparing data.</summary>
    public static string Lenient(ReadOnlySpan<byte> bytes) =>
        IsValidUtf8(bytes) ? StrictUtf8.GetString(bytes) : JoinHalves(bytes) is { } joined ? StrictUtf8.GetString(joined) : Encoding.GetEncoding(1252).GetString(bytes);
}
