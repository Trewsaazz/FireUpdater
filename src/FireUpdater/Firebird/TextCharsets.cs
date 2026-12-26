using System.Text;

namespace FireUpdater.Firebird;

/// <summary>
/// What --text-charset says: one character set for all text, others for some tables or columns, or both, as in
/// WIN1252;LOG.NOTE=DOS850;OLD=DOS437.
/// </summary>
internal sealed class TextCharsets
{
    private readonly Dictionary<string, Encoding> _some = new(StringComparer.OrdinalIgnoreCase);
    private readonly Encoding? _others;

    private TextCharsets(string text)
    {
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // A name can hold an equals sign, a character set cannot.
            var at = part.LastIndexOf('=');
            var charset = part[(at + 1)..].Trim();
            var encoding = TextRepair.ForCharset(charset.ToUpperInvariant())
                ?? throw new UserException($"{charset} is not a character set FireUpdater can convert from.", $"It knows {string.Join(", ", TextRepair.Charsets)}.");
            // What comes later counts, so that an answer can correct an earlier one.
            if (at < 0) _others = encoding;
            else _some[part[..at].Trim()] = encoding;
        }
    }

    public static TextCharsets? Parse(string? text) => string.IsNullOrWhiteSpace(text) ? null : new TextCharsets(text);

    /// <summary>The tables and columns that have their own.</summary>
    public IReadOnlyCollection<string> Names => _some.Keys;

    public Encoding? For(string table, string column) => _some.GetValueOrDefault($"{table}.{column}") ?? _some.GetValueOrDefault(table) ?? _others;
}
