using System.Text;
using FireUpdater.Firebird;

namespace FireUpdater.Tests;

/// <summary>The character sets the program converts from use the tables of Windows. Firebird has its own.</summary>
public sealed class CharsetTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    /// <summary>However a text is cut into pieces, the answer is that for the whole.</summary>
    [Fact]
    public void Text_in_pieces_is_judged_like_the_whole()
    {
        var random = new Random(1);
        var valid = 0;
        for (var round = 0; round < 20000; round++)
        {
            var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, random.Next(12)).Select(_ => random.Next(5) switch { 0 => "a", 1 => "ñ", 2 => "€", 3 => "😀", _ => "\u07FF" })));
            if (text.Length > 0 && random.Next(3) == 0) text[random.Next(text.Length)] = (byte)random.Next(256);
            if (random.Next(5) == 0) text = text[..random.Next(text.Length + 1)];
            var check = new Utf8Check();
            for (var rest = text.AsSpan(); rest.Length > 0;)
            {
                var size = random.Next(1, Math.Min(rest.Length, 6) + 1);
                check.Add(rest[..size]);
                rest = rest[size..];
            }
            Assert.True(TextRepair.IsValidUtf8(text) == check.IsValid, Convert.ToHexString(text));
            if (check.IsValid) valid++;
        }
        Assert.InRange(valid, 5000, 19000);
    }

    [Theory]
    [InlineData("61EDA0BDEDB88062", "61F09F988062")] // a, two halves, b
    [InlineData("EDA0BDEDB880EDA0B5EDB292", "F09F9880F09D9292")]
    [InlineData("C3B1", null)] // right as it is
    [InlineData("F1", null)] // not Unicode
    [InlineData("EDA0BDEDB880F1", null)]
    [InlineData("EDA0BD", null), InlineData("EDB880EDA0BD", null), InlineData("EDA0BDEDB8", null)] // one half, the wrong way round, cut off
    public void Two_halves_make_a_letter(string bytes, string? whole) =>
        Assert.Equal(whole, TextRepair.JoinHalves(Convert.FromHexString(bytes)) is { } joined ? Convert.ToHexString(joined) : null);

    [Fact]
    public async Task Every_character_means_the_same_to_Firebird()
    {
        var database = _folder.File("any.fdb");
        await _folder.Sql("5.0", database, "", create: "");
        // For each byte, or pair of bytes, the UTF-8 that Firebird makes of it, or nothing when it refuses.
        string Query(string charset, string bytes, int last) => $"""
            execute block returns (x varchar(8000)) as
            declare i integer = 0; declare b varchar(2) character set octets; declare c varchar(2) character set {charset}; declare u varchar(8) character set utf8;
            begin
              x = '';
              while (i <= {last}) do
              begin
                begin
                  b = {bytes};
                  c = b; u = c;
                  x = x || hex_encode(cast(u as varchar(8) character set octets));
                  when any do begin end
                end
                x = x || ',';
                i = i + 1;
              end
              suspend;
            end
            """;
        const string Octet = "cast(ascii_char(i) as char(1) character set octets)";
        var different = new List<string>();
        await Parallel.ForEachAsync(TextRepair.Charsets, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = TestFolder.Cancel }, async (charset, _) =>
        {
            var encoding = TextRepair.ForCharset(charset)!;
            var leads = encoding.IsSingleByte ? [-1] : Enumerable.Range(0x80, 0x80).Prepend(-1).ToArray();
            var answers = await _folder.Values("5.0", database, leads.Select(lead => Query(charset, lead < 0 ? Octet : $"x'{lead:X2}' || {Octet}", 255)));
            for (var l = 0; l < leads.Length; l++)
            {
                var theirs = answers[l].Split(',');
                for (var i = 0; i < 256; i++)
                {
                    byte[] bytes = leads[l] < 0 ? [(byte)i] : [(byte)leads[l], (byte)i];
                    var firebird = Encoding.UTF8.GetString(Convert.FromHexString(theirs[i]));
                    // What we refuse needs no agreement. Firebird makes NUL or a replacement sign of what it does not know.
                    if (!TextRepair.TryDecode(encoding, bytes, out var ours) || ours == firebird || firebird is "" or "\0" || firebird.Contains('\uFFFD')) continue;
                    // The Asian sets write some signs in another way. BIG_5 has kana where Windows has private characters,
                    // which a program on Windows turns back into the same bytes.
                    if (!encoding.IsSingleByte && !(ours + firebird).Any(IsLetter) || ours.Any(letter => letter is >= '\uE000' and <= '\uF8FF')) continue;
                    lock (different) different.Add($"{charset} {Convert.ToHexString(bytes)}: {ours}, {firebird}");
                }
            }
        });
        Assert.Equal(["DOS864 25: %, \u066A"], different); // Windows keeps the percent sign, which every program expects

        static bool IsLetter(char letter) => letter is >= '\u3041' and <= '\u30FA' or >= '\u3400' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7A3' or >= '\uF900' and <= '\uFAFF';
    }
}
