using System.Globalization;
using System.Text;

namespace FireUpdater.Tests;

/// <summary>
/// Writes the SQL of a database that nobody thought of: random tables, types, names, character sets, code and rows. The
/// same seed always gives the same database, so that a failure can be repeated.
/// </summary>
internal sealed class RandomDatabase
{
    private readonly Random _random;
    private readonly string _engine;
    private readonly StringBuilder _sql = new();
    private readonly List<Table> _tables = [];
    private readonly List<string> _domains = [], _generators = [], _roles = [];
    private int _names;

    /// <param name="Text">The character set of text, or null for anything else.</param>
    /// <param name="Values">Makes a value that fits, as SQL.</param>
    private sealed record Column(string Name, string Type, string? Text, int Length, Func<string> Values);

    private sealed record Table(string Name, List<Column> Columns)
    {
        public int Rows { get; set; }
        public bool IsParent { get; set; }
    }

    public RandomDatabase(int seed, string engine)
    {
        (_random, _engine) = (new Random(seed), engine);
        var charset = Pick("NONE", "WIN1252", "UTF8", "ISO8859_1", "WIN1251");
        Create = $"page_size {Pick(4096, 8192, 16384)} default character set {charset}";
        Build(charset);
    }

    /// <summary>What follows CREATE DATABASE.</summary>
    public string Create { get; }

    public string Sql => _sql.ToString();

    /// <summary>For isql: all that can be compared as text. The numbers of blobs differ from file to file.</summary>
    public string Dump => "set list on;\n" + string.Concat(_tables.Select(table =>
        $"select {string.Join(", ", table.Columns.Where(column => !column.Type.StartsWith("blob", StringComparison.Ordinal) && !column.Type.Contains('[')).Select(column => column.Text is "OCTETS" or "NONE" ? $"octet_length({column.Name}) as l"
            // 2.x cannot print a text that is longer than its column. trim, because a longer CHAR has more blanks.
            : column.Text == "UNICODE_FSS" && !Has("3.0") ? $"octet_length(trim({column.Name})) as n, substring(trim({column.Name}) from 1 for {column.Length}) as t"
            // Each version prints the 16th digit in its own way.
            : column.Type == "double precision" ? $"case when {column.Name} between -1000 and 1000 then cast({column.Name} as numeric(18,14)) end as d" : column.Name))} from {table.Name} order by id;\n"));

    private bool Has(string version) => string.CompareOrdinal(_engine, version) >= 0;

    private T Pick<T>(params T[] items) => items[_random.Next(items.Length)];

    private bool Chance(int percent) => _random.Next(100) < percent;

    private void Add(string statement) => _sql.Append(statement).Append(";\n");

    private void AddCode(string statement) => _sql.Append("set term ^;\n").Append(statement).Append("^\nset term ;^\n");

    /// <summary>Plain, or in quotes with everything that quotes allow.</summary>
    private string Name(string kind)
    {
        var number = ++_names;
        var name = _random.Next(8) switch
        {
            0 => $"\"{kind} {number} con espacios\"",
            1 => $"\"Año_{number}_ñandú\"",
            2 => $"\"{Pick("ORDER", "OFFSET", "BOOLEAN", "WINDOW", "ROW", "LOCAL", "DECFLOAT", "OVER")}{(Chance(50) ? $" {number}" : $"{number}")}\"",
            3 => $"\"a\"\"b'{number}\"",
            4 => $"\"{kind.ToLowerInvariant()}.{number}|x\"",
            5 => $"{kind}_{number}_".PadRight(Has("4.0") ? Pick(31, 40, 63) : 31, 'X'),
            6 when Has("2.1") => $"\"Привет {number}\"",
            _ => $"{kind}_{number}",
        };
        return name;
    }

    private static readonly Dictionary<string, string> Letters = new()
    {
        ["ASCII"] = "", ["NONE"] = "", ["WIN1252"] = "áéíóúñçüßÀÊ€", ["ISO8859_1"] = "áéíóúñçüßÀÊ", ["UTF8"] = "áñ€Жاの한😀", ["UNICODE_FSS"] = "áñ€Жの",
        ["WIN1250"] = "ąćęłńóśźżŠ", ["ISO8859_2"] = "ąćęłńóśźż", ["WIN1251"] = "ПриветЖ", ["KOI8R"] = "Привет", ["WIN1253"] = "αβγδΩ", ["WIN1254"] = "ğışİ", ["DOS850"] = "áéñçü", ["DOS437"] = "áéñçü",
        ["SJIS_0208"] = "日本語", ["EUCJ_0208"] = "日本語", ["GB_2312"] = "中国", ["BIG_5"] = "中國", ["KSC_5601"] = "한국",
    };

    /// <summary>KOI8R came with 2.1, which itself fails to make a column in EUCJ_0208.</summary>
    private string[] Charsets => [.. Letters.Keys.Where(name => name != (_engine == "2.1" ? "EUCJ_0208" : Has("2.1") ? "" : "KOI8R"))];

    /// <summary>A default collation, or one of the others that character set has.</summary>
    private string Collation(string charset) => Chance(70) ? "" : charset switch
    {
        "WIN1252" => " collate " + Pick("PXW_INTL850", "PXW_SPAN", "WIN1252"),
        "ISO8859_1" => " collate " + Pick("ES_ES", "DE_DE", "FR_FR"),
        "UTF8" when Has("2.1") => " collate " + Pick("UNICODE_CI", "UNICODE", "UCS_BASIC"),
        "WIN1251" => " collate " + Pick("PXW_CYRL", "WIN1251_UA"),
        _ => "",
    };

    private string Text(string charset, int length)
    {
        var letters = "abc XYZ019_'" + Letters[charset] + Letters[charset];
        var text = new StringBuilder();
        // Two UTF-16 units make one character of some alphabets.
        var elements = StringInfo.ParseCombiningCharacters(letters).Select(at => StringInfo.GetNextTextElement(letters, at)).ToArray();
        for (var i = _random.Next(4) switch { 0 => 0, 1 => length, _ => _random.Next(length + 1) }; i > 0; i--) text.Append(elements[_random.Next(elements.Length)]);
        return $"'{text.Replace("'", "''")}'";
    }

    private string Bytes(int length) => $"x'{Convert.ToHexString(Enumerable.Range(0, _random.Next(length + 1)).Select(_ => (byte)_random.Next(256)).ToArray())}'";

    private (string Type, string? Text, int Length, Func<string> Values) Type()
    {
        string Quoted(params string[] values) => $"'{Pick(values)}'";
        (string, string?, int, Func<string>) Plain(string type, Func<string> values) => (type, null, 0, values);
        var choice = _random.Next(Has("4.0") ? 23 : Has("3.0") ? 17 : 16);
        switch (choice)
        {
            case 0: return Plain("smallint", () => Quoted("-32768", "32767", "0", $"{_random.Next(-9, 9)}"));
            case 1: return Plain("integer", () => Quoted("-2147483648", "2147483647", $"{_random.Next()}"));
            case 2: return Plain("bigint", () => Quoted("-9223372036854775808", "9223372036854775807", $"{_random.NextInt64()}"));
            case 3: return Plain("numeric(4,2)", () => Quoted("-99.99", "99.99", "0.01"));
            case 4: return Plain("decimal(9,3)", () => Quoted("-999999.999", $"{_random.Next(1000)}.125"));
            case 5: return Plain("numeric(18,4)", () => Quoted("-99999999999999.9999", "0.0001", $"{_random.NextInt64(1L << 40)}.5"));
            case 6: return Plain("float", () => Quoted("1.5", "-3.25e10", "1e-30", "0"));
            case 7: return Plain("double precision", () => Quoted("0.1", "-1.7e300", "2.3e-300", _random.NextDouble().ToString("R", CultureInfo.InvariantCulture)));
            case 8: return Plain("date", () => Quoted("0001-01-01", "9999-12-31", "2000-02-29", $"{1900 + _random.Next(200)}-05-17"));
            case 9: return Plain("time", () => Quoted("00:00:00", "23:59:59.9999", $"{_random.Next(24)}:30:15.1234"));
            case 10: return Plain("timestamp", () => Quoted("0001-01-01 00:00:00", "9999-12-31 23:59:59.9999", $"{1900 + _random.Next(200)}-12-01 10:20:30.4567"));
            case 11 when Has("2.5"):
            {
                var length = _random.Next(1, 40);
                return ($"{Pick("char", "varchar")}({length}) character set octets", "OCTETS", length, () => Bytes(length));
            }
            case 12: return ($"blob sub_type 0 segment size {Pick(80, 512, 16384)}", null, 0, () => Has("2.5") ? Bytes(Pick(10, 3000)) : "'bytes'");
            case 13:
            {
                var charset = Pick(Charsets);
                return ($"blob sub_type text character set {charset}", null, 0, () => Text(charset, Pick(20, 5000)));
            }
            case 14: return Plain($"{Pick("integer", "varchar(20)", "date")} [1:{_random.Next(2, 5)}{(Chance(30) ? ", 0:2" : "")}]", () => "null"); // SQL cannot fill it
            case 16: return Plain("boolean", () => Pick("true", "false"));
            case 17: return Plain("int128", () => Quoted("170141183460469231731687303715884105727", "-1", "0"));
            case 18: return Plain("decfloat(34)", () => Quoted("9.999999999999999999999999999999999E6144", "-0", "1.10"));
            case 19: return Plain("decfloat(16)", () => Quoted("-1e-383", "NaN", "123.456"));
            case 20: return Plain("timestamp with time zone", () => Quoted("2020-02-02 20:20:20.2020 Europe/Madrid", "1999-12-31 23:59 +05:30"));
            case 21: return Plain("time with time zone", () => Quoted("10:00 America/New_York", "23:59:59.9999 -14:00"));
            case 22: return Plain("numeric(38,6)", () => Quoted("99999999999999999999999999999999.999999", "-0.000001"));
            default:
            {
                var (charset, length) = (Pick(Charsets), Pick(1, 5, 30, 30, 60, 400));
                // Before 4.0 this one only counted the bytes, and 3.0 has to be corrected by hand.
                var most = charset == "UNICODE_FSS" && !Has("3.0") && Chance(40) ? length * 3 : 0;
                return ($"{Pick("varchar", "varchar", "char")}({length}) character set {charset}", charset, length, () => most > 0 && Chance(50) ? $"'{new string('w', _random.Next(1, most + 1))}'" : Text(charset, length));
            }
        }
    }

    private void Build(string charset)
    {
        for (var i = _random.Next(3); i > 0; i--)
        {
            var domain = Name("D");
            Add($"create domain {domain} as {Pick("integer", "numeric(9,2)", $"varchar(20) character set {charset}")}{(Chance(30) ? " default null" : "")}{(Chance(40) ? " check (value is null or value = value)" : "")}");
            _domains.Add(domain);
        }
        for (var i = _random.Next(1, 3); i > 0; i--)
        {
            var generator = Name("G");
            Add($"create generator {generator}");
            Add($"set generator {generator} to {Pick(0, 1, -5, 1234567, _random.Next())}");
            _generators.Add(generator);
        }
        for (var i = _random.Next(3); i > 0; i--)
        {
            _roles.Add(Name("R"));
            Add($"create role {_roles[^1]}");
        }
        var exception = Name("E");
        Add($"create exception {exception} {Text("WIN1252", 60)}");
        // Declared the way old programs did it. Not every one of them is used. The kit of 4.0 has no such library.
        if (!Has("4.0"))
        {
            Add("declare external function F_TRIM cstring(255) returns cstring(255) free_it entry_point 'IB_UDF_rtrim' module_name 'ib_udf'");
            Add("declare external function F_ABS double precision returns double precision by value entry_point 'IB_UDF_abs' module_name 'ib_udf'");
            Add("declare external function SQRT double precision returns double precision by value entry_point 'IB_UDF_sqrt' module_name 'ib_udf'");
        }

        for (var i = _random.Next(1, 6); i > 0; i--) AddTable();
        Add("commit");
        foreach (var table in _tables) Fill(table);
        Add("commit");
        foreach (var table in _tables) AddAround(table, exception);
        Add("commit");
        foreach (var table in _tables.Where(_ => Chance(40))) Change(table);
    }

    private void AddTable()
    {
        var table = new Table(Name("T"), [new Column("ID", "integer", null, 0, () => "0")]);
        var parts = new List<string> { "ID integer not null" };
        for (var i = _random.Next(1, 12); i > 0; i--)
        {
            var name = Name("C");
            var (type, text, length, values) = Type();
            var isNull = type.Contains('[') || Chance(75);
            var fallback = Chance(80) || type.Contains('[') || type.StartsWith("blob", StringComparison.Ordinal) ? "" : text is null ? isNull ? " default null" : "" : length > 3 && text != "OCTETS" ? " default 'x'" : "";
            parts.Add($"{name} {type}{fallback}{(isNull ? "" : " not null")}{(text is null or "OCTETS" ? "" : Collation(text))}");
            table.Columns.Add(new Column(name, type, text, length, isNull ? () => Chance(20) ? "null" : values() : values));
        }
        foreach (var domain in _domains.Where(_ => Chance(30)))
        {
            var name = Name("C");
            parts.Add($"{name} {domain}");
            table.Columns.Add(new Column(name, domain, null, 0, () => Pick("null", "'12'", "'-3'")));
        }
        if (Chance(50)) parts.Add($"{Name("X")} computed by ({Pick("ID * 2", "ID / 3.0", "'<' || ID || '>'", Has("4.0") ? "abs(ID)" : "F_ABS(ID)")})");
        parts.Add(Chance(50) ? "primary key (ID)" : $"constraint {Name("PK")} primary key (ID)");
        if (_tables.Count > 0 && Chance(50))
        {
            var parent = Pick([.. _tables]);
            var name = Name("P");
            parent.IsParent = true;
            parts.Insert(parts.Count - 1, $"{name} integer");
            parts.Add($"constraint {Name("FK")} foreign key ({name}) references {parent.Name} (ID){Pick("", " on delete cascade", " on update cascade on delete set null")}");
            table.Columns.Add(new Column(name, "integer", null, 0, () => parent.Rows == 0 || Chance(20) ? "null" : $"{_random.Next(1, parent.Rows + 1)}"));
        }
        if (Chance(30)) parts.Add($"constraint {Name("CK")} check (ID > -1)");
        Add($"create table {table.Name} (\n    {string.Join(",\n    ", parts)}\n)");
        // Set here, because a table that is made later may point to these rows.
        table.Rows = Pick(0, 1, 3, 40, 40, 300);
        _tables.Add(table);
    }

    private void Fill(Table table)
    {
        for (var row = 1; row <= table.Rows; row++)
            Add($"insert into {table.Name} ({string.Join(", ", table.Columns.Select(column => column.Name))}) values ({row}, {string.Join(", ", table.Columns.Skip(1).Select(column => column.Values()))})");
    }

    /// <summary>Indexes, code, permissions and comments. After the rows, so that no trigger changes them.</summary>
    private void AddAround(Table table, string exception)
    {
        foreach (var column in table.Columns.Skip(1).Where(column => !column.Type.StartsWith("blob", StringComparison.Ordinal) && !column.Type.Contains('[') && column.Length <= 60 && Chance(30)))
            Add($"create {Pick("", "descending ")}index {Name("I")} on {table.Name} ({column.Name}{(Chance(30) ? ", ID" : "")})");
        if (Chance(40)) Add($"create index {Name("I")} on {table.Name} computed by ({Pick("ID * 2", "ID || 'x'")})");
        // Since 2.1, UPPER refuses some letters of BIG_5, and DOS437 has no capital for some of its own. A 2.0 server crashes
        // on a calculated index of a short text with accents and a collation, because it reserves too little for the key.
        if (table.Columns.Find(column => column.Text is not (null or "OCTETS" or "BIG_5" or "DOS437") && column.Length <= 60 && (Has("2.1") || column.Text != "ISO8859_1")) is { } word && Chance(50)) Add($"create index {Name("I")} on {table.Name} computed by (upper({word.Name}))");

        var some = table.Columns.Where(column => !column.Type.Contains('[') && Chance(60)).DefaultIfEmpty(table.Columns[0]).ToList();
        var view = Name("V");
        if (Chance(60)) Add($"create view {view} ({string.Join(", ", some.Select((_, i) => $"A{i}"))}) as select {string.Join(", ", some.Select(column => "t." + column.Name))} from {table.Name} t{Pick("", " where t.ID > 1", $" left join {table.Name} u on u.ID = t.ID + 1")}");
        else view = table.Name;

        var generator = Pick([.. _generators]);
        if (Chance(60))
            AddCode($"""
                create trigger {Name("TR")} for {table.Name} {Pick("active", "inactive")} before insert position {_random.Next(5)} as
                begin
                  /* cuando no hay número: ñ */
                  if (new.ID is null) then new.ID = gen_id({generator}, 1);
                  if (new.ID < -100) then exception {exception};
                end
                """);
        var procedure = Name("SP");
        if (Chance(60))
            AddCode($"""
                create procedure {procedure} (A integer, B varchar(20) = 'ñ') returns (N integer, S varchar(255)) as
                declare variable D double precision;
                begin
                  for select ID, {(Has("4.0") ? "trim(ID)" : "F_TRIM(ID)")} from {table.Name} where ID >= :A into :N, :S do
                  begin
                    D = {Pick("SQRT(N)", Has("4.0") ? "N" : "F_ABS(-N)", "N")};
                    suspend;
                  end
                  when any do begin N = -1; end
                end
                """);
        else procedure = "";
        foreach (var role in _roles.Append("PUBLIC").Append("MARIA").Where(_ => Chance(40)))
        {
            Add($"grant {Pick("select", "all", "select, delete", $"update ({table.Columns[^1].Name})")} on {table.Name} to {role}{(role == "MARIA" && Chance(50) ? " with grant option" : "")}");
            if (procedure != "") Add($"grant execute on procedure {procedure} to {role}");
        }
        if (_roles.Count > 0 && Chance(30)) Add($"grant {_roles[0]} to JOE{Pick("", " with admin option")}");
        if (Chance(40)) Add($"comment on table {table.Name} is {Text("UNICODE_FSS", 80)}");
        if (Chance(40)) Add($"comment on column {table.Name}.{table.Columns[^1].Name} is {Text("UNICODE_FSS", 80)}");
        if (procedure != "" && Chance(30)) Add($"comment on procedure {procedure} is {Text("UNICODE_FSS", 3000)}");
        if (Has("2.1") && Chance(20)) Add($"create global temporary table {Name("GT")} (ID integer not null primary key, S varchar(10)) on commit {Pick("delete", "preserve")} rows");
        if (!Has("3.0")) return;
        if (Chance(50)) AddCode($"create function {Name("FN")} (A integer) returns integer as begin return (select max(ID) from {table.Name} where ID > :A); end");
        if (Chance(40))
        {
            var package = Name("PG");
            AddCode($"create package {package} as begin function F (A integer) returns integer; end");
            AddCode($"create package body {package} as begin function F (A integer) returns integer as begin return A + 1; end end");
        }
        if (Chance(40)) Add($"create table {Name("T")} (ID integer generated by default as identity{(Chance(50) ? $" (start with {_random.Next(100)})" : "")} primary key, B boolean)");
    }

    /// <summary>What a database goes through in its life: rows stay in the format they were written in.</summary>
    private void Change(Table table)
    {
        var added = new Column(Name("C"), "varchar(30) character set WIN1252", "WIN1252", 30, () => Text("WIN1252", 30));
        Add($"alter table {table.Name} add {added.Name} {added.Type}");
        Add("commit");
        table.Columns.Add(added);
        if (table.Rows > 1)
        {
            Add($"update {table.Name} set {added.Name} = {added.Values()} where ID = 1");
            if (!table.IsParent) Add($"delete from {table.Name} where ID = {table.Rows}");
        }
        Add("commit");
        Add($"alter table {table.Name} alter {added.Name} type varchar({Pick(31, 60)}) character set WIN1252");
        Add("commit");
    }
}
