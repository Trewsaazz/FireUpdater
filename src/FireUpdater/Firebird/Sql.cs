namespace FireUpdater.Firebird;

internal static class Sql
{
    /// <summary>A name in double quotes, which dialect 3 needs for anything that is not a plain name.</summary>
    public static string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    /// <summary>A name as a database of this dialect accepts it: dialect 1 has no quoted names.</summary>
    public static string Name(string name, int dialect) => dialect == 1 ? name : Quote(name);

    /// <summary>
    /// How to read a column as the bytes it holds. From 3.0 on the engine checks a CHAR in UNICODE_FSS for a reader without
    /// a character set, and refuses letters such as emoji that it stored itself.
    /// </summary>
    public static string Raw(string name, int charset, int type, int length) =>
        charset == 3 && type == 14 ? $"cast({Quote(name)} as varchar({length}) character set octets)" : Quote(name);

    public static string Text(string value) => $"'{value.Replace("'", "''")}'";
}
