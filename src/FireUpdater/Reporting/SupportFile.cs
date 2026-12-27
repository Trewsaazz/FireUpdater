using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace FireUpdater.Reporting;

/// <summary>
/// What a bug report needs: versions, the kind of database, and what each step said. Never what is in the database: names
/// are replaced, and of a list of rows only the length is told.
/// </summary>
internal sealed partial class SupportFile(IProgressView view) : IProgressView
{
    private readonly StringBuilder _text = new();
    private readonly Stopwatch _sinceBegin = new();
    private string _step = "";

    public async Task<string> Write(UpgradeOptions options, CancellationToken cancel)
    {
        Line("FireUpdater", typeof(SupportFile).Assembly.GetName().Version!.ToString(3));
        Line("Windows", $"{Environment.OSVersion.Version}, {RuntimeInformation.OSArchitecture}, code page {AnsiPath.GetACP()}");
        Line("Computer", $"{Environment.ProcessorCount} processors, {Words.Size(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)} of memory");
        Line("Engines", string.Join(", ", Directory.EnumerateDirectories(Path.Combine(AppContext.BaseDirectory, "engines")).Select(Path.GetFileName).Order()));
        await Check(options, cancel);
        return _text.ToString();
    }

    private async Task Check(UpgradeOptions options, CancellationToken cancel)
    {
        Line("Upgrade", $"from {(options.Source.IsServer ? "a server" : "a file")} to {options.Target.Version}, names as {options.NameCharset ?? "they are"}, text as {Hide(options.DataCharset ?? "it is", [])}");
        if (!options.Source.IsServer && File.Exists(options.Source.Path))
        {
            Line("File", Words.Size(new FileInfo(options.Source.Path).Length));
            try
            {
                if (BackupFile.Read(options.Source.Path) is { } backup) Line("Backup", $"format {backup.Format}");
                else
                {
                    var header = HeaderPage.Read(options.Source.Path);
                    Line("Database", $"structure {header.Ods}, pages of {header.PageSize}, dialect {header.Dialect}{(header.ReadOnly ? ", read-only" : "")}{(header.Files.Count > 0 ? $", {header.Files.Count} files" : "")}");
                }
            }
            catch (UserException) { } // the check says the same
        }
        var upgrader = new Upgrader(options, this);
        try
        {
            var result = await upgrader.Check(cancel);
            Line("Contents", result.SourceDescription);
            foreach (var problem in result.Problems) Line(problem.Kind.ToString(), $"{Hide(problem.Title, result.Names)} ({Words.Count(problem.Items.Count, "line")})");
            Line("Outcome", result.IsBlocked ? "stopped" : "can be upgraded");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Line("Outcome", $"{error.GetType().Name}{(error is FirebirdException known ? $" {known.Code}" : "")}: {Hide(error.Message.Split('\n')[0], [options.Source.DisplayName])}");
            foreach (var place in (error.StackTrace ?? "").Split('\n').Where(line => line.Contains("FireUpdater.", StringComparison.Ordinal)).Take(8)) Line("", Place().Replace(place, "").Trim());
        }
    }

    /// <summary>
    /// Takes out the names of this database, and whatever stands in quotes, in capitals or looks like a path. The second is
    /// for messages that come before the names are known, and for values in the text of a rule.
    /// </summary>
    internal static string Hide(string text, IReadOnlyCollection<string> names)
    {
        foreach (var name in names.Where(name => name.Length > 2).OrderByDescending(name => name.Length))
            text = Regex.Replace(text, $@"(?<![\w$]){Regex.Escape(name)}(?![\w$])", "[name]", RegexOptions.IgnoreCase);
        return Private().Replace(text.ReplaceLineEndings(" "), "[...]");
    }

    private void Line(string label, string text) => _text.AppendLine($"{label,-12}{text}");

    void IProgressView.Begin(string step)
    {
        _step = step;
        _sinceBegin.Restart();
        view.Begin(step);
    }

    void IProgressView.Detail(string text, double done) => view.Detail(text, done);

    void IProgressView.End(string summary)
    {
        // On a server the summary of the first step has its name.
        Line(_step, $"{summary.Split(" on ")[0]} ({_sinceBegin.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s)");
        view.End(summary);
    }

    [GeneratedRegex(@"""[^""]*""|'[^']*'|\S*[\\/=]\S*|\b(?!SQL|BLOB|UTF8|NONE)[\p{Lu}_$][\p{Lu}\d_$]{2,}\b")]
    private static partial Regex Private();

    /// <summary>The path of the source file on the computer where this was built.</summary>
    [GeneratedRegex(@" in \S.*(?=:line)|\r")]
    private static partial Regex Place();
}
