namespace FireUpdater.Upgrading;

/// <summary>Compares two existing databases, wherever they are and whatever their versions.</summary>
internal static class Verifier
{
    public static async Task<List<Difference>> Run(Location first, Location second, UpgradeOptions login, IProgressView view, CancellationToken cancel)
    {
        foreach (var file in new[] { first, second }.Where(location => !location.IsServer && !File.Exists(location.Path))) throw new UserException($"There is no file {file.Path}.");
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
                session.SourceRequest = session.SourceRequest with { Engine = Engine.ForSource(Engine.VersionIn(identity.EngineVersion)).Version };
            }
            else
            {

                work.RequireSpace(HeaderPage.FilesOf(location.Path).Sum(file => new FileInfo(file).Length) + (64 << 20));
                await session.TakeFile(location.Path, copyName, cancel);
            }
            var fingerprint = await session.ReadSource(cancel);
            if (fingerprint.Limbo.Count > 0) throw new UserException($"{location}: {Checker.LimboTitle(fingerprint.Limbo)}.", Checker.LimboAdvice);
            if (fingerprint.ForeignCollations.Count > 0) throw new UserException($"{location}: {Checker.ForeignCollations(location.IsServer).Title}.", Checker.ForeignCollations(location.IsServer).Advice);
            // First: such names are also why the tables cannot be read.
            if (fingerprint.RowsAreMissing) throw new UserException($"{location} has names that were stored without a character set.", "Choose the one they were typed in: --names-charset, for example WIN1252.");
            if (fingerprint.UnreadableTables.Count > 0) throw new UserException($"{location}: {Checker.UnreadableTitle(fingerprint.UnreadableTables.Count)}.", string.Join(Environment.NewLine, Checker.Unreadable(fingerprint.UnreadableTables)));
            view.End($"{fingerprint.EngineVersion}, {Words.Count(fingerprint.Tables.Count, "table")}, {Words.Count(fingerprint.Tables.Sum(table => table.Rows), "row")}");
            return fingerprint;
        }
    }
}
