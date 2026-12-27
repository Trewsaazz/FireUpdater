using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FireUpdater.Reporting;

/// <summary>Writes what was done as a page for people and as JSON for programs.</summary>
internal static class Report
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Writes NAME.report.html and NAME.report.json next to the result, and returns the first.</summary>
    public static string Write(UpgradeResult result)
    {
        var name = result.Output is { IsServer: false } file ? Path.ChangeExtension(file.Path, null) : Path.GetFullPath(Path.GetFileNameWithoutExtension(result.Output!.DisplayName));
        try { return Write(result, name); }
        // The upgrade itself is done by now, so its report is worth another try.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Write(result, Path.Combine(Path.GetTempPath(), Path.GetFileName(name))); }
    }

    private static string Write(UpgradeResult result, string name)
    {
        var free = Free(name);
        var page = free + ".report.html";
        File.WriteAllText(page, Html(result), new UTF8Encoding(false));
        File.WriteAllText(free + ".report.json", JsonSerializer.Serialize(Content(result), Json), new UTF8Encoding(false));
        return page;
    }

    /// <summary>The report of an earlier upgrade is not ours to replace.</summary>
    private static string Free(string name)
    {
        var free = name;
        for (var number = 2; File.Exists(free + ".report.html") || File.Exists(free + ".report.json"); number++) free = $"{name}-{number}";
        return free;
    }

    /// <summary>False when the reports next to a result say that it was made from another database, such as sales.gdb beside sales.fdb.</summary>
    public static bool IsFrom(string result, string source)
    {
        try
        {
            var made = Directory.EnumerateFiles(Path.GetDirectoryName(result)!, Path.GetFileNameWithoutExtension(result) + "*.report.json").Select(report =>
            {
                using var content = JsonDocument.Parse(File.ReadAllText(report));
                return Path.GetFileName(content.RootElement.GetProperty("source").GetString()); // the folder may have been moved
            }).ToList();
            return made.Count == 0 || made.Contains(Path.GetFileName(source), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { return true; }
    }

    /// <summary>The same for programs.</summary>
    public static object Content(UpgradeResult result) => new
    {
        source = result.Source.ToString(), sourceVersion = result.SourceVersion, target = result.Target, output = result.Output?.ToString(), verified = result.Verified,
        started = result.Started, seconds = Math.Round(result.Duration.TotalSeconds, 1), estimatedSecondsLeft = result.Output is null ? Math.Round(result.Estimate.TotalSeconds) : 0, tables = result.Tables, rows = result.Rows,
        problems = result.Problems.Select(problem => new { problem.Kind, problem.Title, problem.Items, problem.Advice, question = problem.Question is { } question ? Question(question) : null }),
        repairs = result.Repairs, differences = result.Differences, tableRows = result.TableRows,
    };

    /// <summary>The same text in every character set, for a person to pick from.</summary>
    private static object Question(CharsetQuestion question) => new
    {
        option = question.AboutNames ? "--names-charset" : "--text-charset", suggestion = question.Suggestion,
        previews = TextRepair.Charsets.ToDictionary(charset => charset, charset => question.Samples.Take(4).Select(sample => question.Preview(sample, charset))),
    };

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");

    private static string Start(string title) => $$"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{E(title)}}</title>
            <style>
            :root { color-scheme: light dark; --ink: #241a1c; --soft: #6d5d60; --line: #e2d8d6; --page: #fffdfb; --good: #1f6b3a; --bad: #a3182c; --warn: #8a5a00; }
            @media (prefers-color-scheme: dark) { :root { --ink: #f1e7e4; --soft: #b5a5a3; --line: #42363a; --page: #1b1416; --good: #7fd19b; --bad: #ff8f9c; --warn: #f0bf62; } }
            body { font: 16px/1.5 "Segoe UI", system-ui, sans-serif; color: var(--ink); background: var(--page); max-width: 60rem; margin: 0 auto; padding: 2.5rem 1.25rem 4rem; }
            h1 { font-size: 1.75rem; line-height: 1.25; margin: 0 0 .25rem; text-wrap: balance; }
            h2 { font-size: 1.15rem; margin: 2.5rem 0 .75rem; }
            h3 { font-size: 1rem; margin: 1.5rem 0 .25rem; }
            p { margin: .25rem 0; max-width: 45rem; }
            .good { color: var(--good); } .bad { color: var(--bad); } .warn { color: var(--warn); }
            .soft { color: var(--soft); }
            dl { display: grid; grid-template-columns: max-content 1fr; gap: .25rem 1.5rem; margin: 1.5rem 0 0; }
            dt { color: var(--soft); } dd { margin: 0; overflow-wrap: anywhere; }
            ul { margin: .5rem 0; padding-left: 1.25rem; overflow-wrap: anywhere; }
            table { border-collapse: collapse; width: 100%; }
            th, td { text-align: left; padding: .35rem .75rem .35rem 0; border-bottom: 1px solid var(--line); overflow-wrap: anywhere; }
            .number { text-align: right; font-variant-numeric: tabular-nums; }
            </style>
            </head>
            <body>

        """;

    /// <summary>One page about a whole folder, with a link to the report of each database.</summary>
    public static string WriteFolder(string folder, Engine target, IEnumerable<FolderItem> items)
    {
        var free = Free(Path.Combine(folder, "fireupdater"));
        var page = new StringBuilder(Start($"Databases to {target}"));
        page.Append($"<h1>Databases to {E(target.ToString())}</h1><p class=\"soft\">{DateTime.Now:yyyy-MM-dd HH:mm}</p>");
        page.Append("<table><thead><tr><th>Database</th><th>Was</th><th>Outcome</th></tr></thead><tbody>");
        foreach (var item in items)
        {
            var name = item.Report is null ? E(item.Name) : $"<a href=\"{E(new Uri(item.Report).AbsoluteUri)}\">{E(item.Name)}</a>";
            var state = item.Code switch { ExitCodes.Done => "good", ExitCodes.NeedsDecision => "warn", _ => "bad" };
            page.Append($"<tr><td>{name}</td><td>{E(item.Version)}</td><td class=\"{state}\">{E(item.Outcome)}{string.Concat(item.ToDo.Select(todo => $"<br><span class=\"soft\">{E(todo)}</span>"))}</td></tr>");
        }
        File.WriteAllText(free + ".report.html", page.Append("</tbody></table></body></html>\n").ToString(), new UTF8Encoding(false));
        return free + ".report.html";
    }

    private static string Html(UpgradeResult result)
    {
        var (verdict, state) = result switch
        {
            { Verified: true } => ("Upgraded, and every row is identical", "good"),
            { Output: not null } => ("The result is not identical", "bad"),
            { IsBlocked: true } => ("Something must be fixed or answered first", "warn"),
            _ => ("Can be upgraded", "good"),
        };
        var page = new StringBuilder();
        page.Append(Start($"{result.Source.DisplayName} to Firebird {result.Target}"));
        page.Append($"""
            <h1>{E(result.Source.DisplayName)} to Firebird {E(result.Target)}</h1>
            <p class="{state}"><strong>{verdict}</strong></p>
            <dl>
            <dt>Source</dt><dd>{E(result.Source.ToString())}</dd>
            <dt>Was</dt><dd>Firebird {E(result.SourceVersion)}, {E(result.SourceDescription)}</dd>
            """);
        if (result.Output is not null) page.Append($"<dt>Result</dt><dd>{E(result.Output.ToString())}</dd>");
        page.Append($"<dt>Data</dt><dd>{E(Words.Count(result.Tables, "table"))}, {E(Words.Count(result.Rows, "row"))}</dd>");
        page.Append($"<dt>Date</dt><dd>{result.Started:yyyy-MM-dd HH:mm}, took {(int)result.Duration.TotalMinutes} min {result.Duration.Seconds} s</dd></dl>");

        var errors = result.Differences.Where(difference => difference.Severity == Severity.Error).ToList();
        if (errors.Count > 0) List("What is different", errors);

        if (result.Problems.Count > 0)
        {
            page.Append("<h2>What to know</h2>");
            foreach (var problem in result.Problems.OrderBy(problem => problem.Kind))
            {
                page.Append($"<h3 class=\"{problem.Kind switch { ProblemKind.Blocks => "bad", ProblemKind.NeedsAnswer => "warn", _ => "" }}\">{E(problem.Title)}</h3><p>{E(problem.Advice)}</p>");
                if (problem.Items.Count > 0) page.Append($"<ul>{string.Concat(problem.Items.Select(item => $"<li>{E(item)}</li>"))}</ul>");
            }
        }
        if (result.Repairs.Count > 0) page.Append($"<h2>What was repaired</h2><ul>{string.Concat(result.Repairs.Select(repair => $"<li>{E(repair)}</li>"))}</ul>");
        var notes = result.Differences.Where(difference => difference.Severity != Severity.Error).ToList();
        if (notes.Count > 0) List("Other changes", notes);

        // Both are "4.0" or like it, so they compare as text.
        var hasNewTypes = string.CompareOrdinal(result.SourceVersion, "4.0") < 0 && string.CompareOrdinal(result.Target, "4.0") >= 0;
        if (result.Output is not null)
            page.Append($"""
                <h2>What to do next</h2>
                <ul>
                <li>Try your programs with the new database before you retire the old one. The data is the same, but an old program may still need a newer Firebird client library, or a changed login.</li>
                {(hasNewTypes ? "<li>When an old program meets a data type it does not know, set DataTypeCompatibility = 3.0 (or 2.5) for this database in the new server's databases.conf. Since Firebird 4.0, CURRENT_TIMESTAMP has a time zone and sums have more digits.</li>" : "")}
                <li>User names and passwords are not inside a database. Move them with: fireupdater users SECURITY-DATABASE</li>
                <li>If programs reach the database by an alias, point the alias to the new file (databases.conf; aliases.conf before Firebird 3.0).</li>
                </ul>
                """);

        if (result.TableRows.Count > 0)
        {
            page.Append("<h2>Tables</h2><table><thead><tr><th>Table</th><th class=\"number\">Rows</th><th>Compared</th></tr></thead><tbody>");
            foreach (var table in result.TableRows)
                page.Append($"<tr><td>{E(table.Name)}</td><td class=\"number\">{table.Rows:N0}</td><td class=\"{(table.Identical ? "good" : "bad")}\">{(table.Identical ? "identical" : "different")}</td></tr>");
            page.Append("</tbody></table>");
        }
        return page.Append("</body></html>\n").ToString();

        void List(string title, List<Difference> differences) =>
            page.Append($"<h2>{title}</h2><ul>{string.Concat(differences.Select(difference => $"<li>{E(difference.What)} {E(difference.Detail)}</li>"))}</ul>");
    }
}
