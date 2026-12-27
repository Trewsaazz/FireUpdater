namespace FireUpdater.Upgrading;

/// <summary>Compares two existing databases, wherever they are and whatever their versions.</summary>
internal static class Verifier
{
    public static async Task<List<Difference>> Run(Location first, Location second, UpgradeOptions login, IProgressView view, CancellationToken cancel)
    {
        using var awake = Running.KeepAwake();
        using var work = new WorkArea(login.WorkFolder ?? WorkArea.Temp);
        var before = await Read(first, "first.fdb", login.User, login.Password, login);
        var after = await Read(second, "second.fdb", login.TargetUser ?? login.User, login.TargetPassword ?? login.Password, login with { NameCharset = null, DataCharset = null });
        var replaced = before.Functions.Where(LegacyFunctions.IsStandard).Select(function => function.Name)
            .Where(name => after.Functions.All(function => function.Name != name) && after.Objects.ContainsKey($"RDB$FUNCTIONS {name}")).ToList();
        return Comparer.Compare(before, after, replaced);

        async Task<Fingerprint> Read(Location location, string copyName, string? user, string? password, UpgradeOptions charsets)
        {
            view.Begin(copyName.StartsWith("first", StringComparison.Ordinal) ? "First" : "Second");
            var session = new Session(charsets with { Source = location }, work, view) { ReadViews = !first.IsServer && !second.IsServer };
            if (location.IsServer)
            {
                session.SourceRequest = new WorkerRequest(WorkerTask.Fingerprint, Engine.V50.Version, location.Connection, user, password);
                var identity = await session.Source<Identity>(WorkerTask.Identify, cancel);
                var version = System.Text.RegularExpressions.Regex.Match(identity.EngineVersion, @"V(\d\.\d)").Groups[1].Value;
                session.SourceRequest = session.SourceRequest with { Engine = Engine.ForSource(version).Version };
            }
            else
            {
                if (!File.Exists(location.Path)) throw new UserException($"There is no file {location.Path}.");
                work.RequireSpace((BackupFile.Read(location.Path) is null && HeaderPage.Read(location.Path).Files is { Count: > 0 } files ? files.Sum(file => new FileInfo(file.Path).Length) : new FileInfo(location.Path).Length) + (64 << 20));
                await session.TakeFile(location.Path, copyName, cancel);
            }
            var fingerprint = await session.ReadSource(cancel);
            if (fingerprint.Limbo.Count > 0) throw new UserException($"{location}: {Checker.LimboTitle(fingerprint.Limbo)}.", Checker.LimboAdvice);
            if (fingerprint.UnreadableTables.Count > 0) throw new UserException($"{location}: {Checker.UnreadableTitle(fingerprint)}.", string.Join(Environment.NewLine, Checker.Unreadable(fingerprint)));
            if (fingerprint.RowsAreMissing) throw new UserException($"{location} has names that were stored without a character set.", "Choose the one they were typed in: --names-charset, for example WIN1252.");
            view.End($"{fingerprint.EngineVersion}, {Words.Count(fingerprint.Tables.Count, "table")}, {Words.Count(fingerprint.Tables.Sum(table => table.Rows), "row")}");
            return fingerprint;
        }
    }
}
