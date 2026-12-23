namespace FireUpdater.Firebird;

internal static class Sql
{
    /// <summary>A name in double quotes, which dialect 3 needs for anything that is not a plain name.</summary>
    public static string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    /// <summary>A name as a database of this dialect accepts it: dialect 1 has no quoted names.</summary>
    public static string Name(string name, int dialect) => dialect == 1 ? name : Quote(name);

    public static string Text(string value) => $"'{value.Replace("'", "''")}'";
}
