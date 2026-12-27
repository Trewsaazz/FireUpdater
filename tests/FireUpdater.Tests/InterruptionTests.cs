using System.Diagnostics;
using System.Text.Json;

namespace FireUpdater.Tests;

/// <summary>What is left when the program, or one it started, is killed in the middle.</summary>
public sealed class InterruptionTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    /// <summary>Runs an upgrade that says when each step begins, so that something can happen right then.</summary>
    private async Task<(int Code, List<JsonElement> Lines)> Upgrade(string source, Action<Process, string>? atStep = null, string target = "5.0")
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "fireupdater.exe"), ["upgrade", source, "--json", "--to", target])
            { RedirectStandardOutput = true, RedirectStandardInput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, CreateNoWindow = true })!;
        process.StandardInput.Close();
        var lines = new List<JsonElement>();
        while (await process.StandardOutput.ReadLineAsync(TestFolder.Cancel) is { } line)
        {
            var message = JsonDocument.Parse(line).RootElement;
            lines.Add(message);
            if (message.TryGetProperty("step", out var step) && !message.TryGetProperty("summary", out _) && !message.TryGetProperty("detail", out _)) atStep?.Invoke(process, step.GetString()!);
        }
        await process.WaitForExitAsync(TestFolder.Cancel);
        return (process.ExitCode, lines);
    }

    [Theory]
    [InlineData("Copy"), InlineData("Read"), InlineData("Check"), InlineData("Convert"), InlineData("Repair"), InlineData("Verify")]
    public async Task A_killed_run_leaves_nothing_that_looks_finished_and_the_next_one_cleans_up(string step)
    {
        var source = _folder.Fixture("fb21-employee");
        var before = TestFolder.Hash(source);

        // On a busy computer the run gets further before it is killed, or is even done.
        var (code, lines) = (ExitCodes.Done, new List<JsonElement>());
        for (var attempt = 1; code == ExitCodes.Done && attempt <= 20; attempt++)
        {
            foreach (var finished in Directory.EnumerateFiles(_folder.Path, "*.fb50.*")) File.Delete(finished);
            (code, lines) = await Upgrade(source, (process, name) =>
            {
                if (name != step) return;
                Thread.Sleep(150 / attempt); // into the step
                process.Kill();
            });
        }
        Assert.NotEqual(ExitCodes.Done, code);
        step = lines.Last(line => line.TryGetProperty("step", out _)).GetProperty("step").GetString()!;

        Assert.DoesNotContain(_folder.Contents, name => name.Contains(".fb50", StringComparison.Ordinal));
        Assert.Equal(before, TestFolder.Hash(source));

        // Nothing it started still holds those files, or they could not be removed.
        (code, lines) = await Upgrade(source);
        Assert.Equal(ExitCodes.Done, code);
        // An empty folder is removed without a word.
        if (step != "Copy") Assert.Contains(lines, line => line.TryGetProperty("summary", out var text) && text.GetString()!.Contains("interrupted run", StringComparison.Ordinal));
        Assert.Equal(["fb21-employee.fb50.fdb", "fb21-employee.fb50.report.html", "fb21-employee.fb50.report.json", "fb21-employee.fdb"], _folder.Contents);

        // What was done is not done again, but everything is always compared.
        var steps = Steps(lines);
        Assert.Equal(step is "Convert" or "Repair" or "Verify", steps.Contains("Continue"));
        Assert.Equal(step is "Copy" or "Read" or "Check", steps.Contains("Read"));
        Assert.Equal(step != "Verify", steps.Contains("Convert"));
        Assert.Contains("Verify", steps);
    }

    private static HashSet<string> Steps(List<JsonElement> lines) => lines.Where(line => line.TryGetProperty("step", out _)).Select(line => line.GetProperty("step").GetString()!).ToHashSet();

    [Theory]
    [InlineData("source"), InlineData("target"), InlineData("file")]
    public async Task What_a_killed_run_had_done_is_not_used_for_anything_else(string changed)
    {
        var source = _folder.Fixture("fb21-employee");
        await Upgrade(source, (process, name) => { if (name == "Verify") process.Kill(); });
        var progress = Assert.Single(Directory.EnumerateFiles(_folder.Path, SavePoint.Name, SearchOption.AllDirectories));
        if (changed == "source") await _folder.Sql("2.5", source, "insert into country values ('Spain', 'Euro');");
        if (changed == "file") await File.WriteAllTextAsync(progress, "{ \"Key\": ", TestFolder.Cancel); // half written, or of another version

        var (code, lines) = await Upgrade(source, target: changed == "target" ? "4.0" : "5.0");

        Assert.Equal(ExitCodes.Done, code);
        Assert.DoesNotContain("Continue", Steps(lines));
        Assert.Contains("Read", Steps(lines));
        Assert.DoesNotContain(_folder.Contents, name => name.StartsWith("fireupdater-", StringComparison.Ordinal));
        if (changed == "source") Assert.Equal("Euro", await _folder.Value("5.0", _folder.File("fb21-employee.fb50.fdb"), "select currency from country where country = 'Spain'"));
    }

    [Theory]
    [InlineData("Read", "fireupdater.exe"), InlineData("Check", "2.5/gbak.exe"), InlineData("Check", "5.0/gbak.exe")]
    [InlineData("Convert", "2.5/gbak.exe"), InlineData("Convert", "5.0/gbak.exe"), InlineData("Verify", "fireupdater.exe")]
    public async Task An_engine_that_is_killed_is_reported_and_leaves_nothing(string step, string program)
    {
        var source = _folder.Fixture("fb21-employee");
        var killed = false;

        // An engine can be done in a third of a second, and a busy computer looks for it too late. Then the upgrade succeeds.
        (int Code, List<JsonElement> Lines) run = (0, []);
        for (var attempt = 0; attempt < 10 && !killed; attempt++)
        {
            foreach (var finished in Directory.EnumerateFiles(_folder.Path, "*.fb50.*")) File.Delete(finished);
            run = await Upgrade(source, (process, name) =>
            {
                for (var wait = Stopwatch.StartNew(); name == step && !killed && wait.ElapsedMilliseconds < 1000;)
                    foreach (var child in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program)).Where(child => ParentOf(child) == process.Id && FileOf(child).EndsWith(program, StringComparison.OrdinalIgnoreCase)))
                    {
                        child.Kill();
                        killed = true;
                    }
            });
        }
        var (code, lines) = run;

        Assert.True(killed);
        Assert.Equal(ExitCodes.Failed, code);
        Assert.False(string.IsNullOrEmpty(lines[^1].GetProperty("error").GetString()));
        Assert.Equal(["fb21-employee.fdb"], _folder.Contents);
    }

    private static string FileOf(Process process)
    {
        try { return process.MainModule?.FileName.Replace('\\', '/') ?? ""; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return ""; } // it has just started or ended
    }

    /// <summary>Some checks use several connections at once, where .NET wraps the error of one in another.</summary>
    [Fact]
    public async Task A_connection_that_is_refused_later_is_told_with_its_reason()
    {
        await _folder.Sql("2.5", _folder.File("a.fdb"), """
            create table t (id integer not null primary key);
            create generator connections;
            create exception full_up 'no more connections';
            set term ^;
            create trigger only_one on connect as begin if (gen_id(connections, 1) > 1) then exception full_up; end^
            set term ;^
            """, create: "");
        // Not the owner, for whom connections skip such triggers.
        var request = new WorkerRequest(WorkerTask.BrokenKeys, "2.5", _folder.File("a.fdb"), "JOE") { Threads = 2 };

        var error = await Assert.ThrowsAsync<FirebirdException>(() => WorkerProcess.Run<List<BrokenKey>>(request, _folder.Path, null, TestFolder.Cancel));
        Assert.Contains("no more connections", error.Message);
    }

    /// <summary>What a power cut leaves of a database: transactions that never ended, and pages that belong to nothing.</summary>
    [Theory]
    [InlineData("2.5"), InlineData("3.0"), InlineData("4.0")]
    public async Task A_database_whose_server_was_killed_while_it_wrote_arrives_whole(string engine)
    {
        var source = _folder.File("source.fdb");
        await _folder.Sql(engine, source, "create table t (id integer not null primary key, name varchar(200), note blob); create index t_name on t (name);", create: "page_size 4096");
        var work = string.Concat(Enumerable.Range(0, 2000).Select(round => $"""
            execute block as declare i integer = 0; begin while (i < 1000) do begin i = i + 1;
                insert into t values ({round * 1000} + :i, 'row ' || :i, rpad('', 900, 'x')); update t set name = 'changed', note = 'short' where id = :i; end end^
            commit^
            {(round == 0 ? "shell echo done>first.txt^" : "")}

            """));
        await File.WriteAllTextAsync(_folder.File("work.sql"), $"set term ^;\n{work}", TestFolder.Cancel);
        using (var end = new CancellationTokenSource())
        {
            var writing = Tool.Run(new Engine(engine), "isql", ["-q", "-bail", "-i", "work.sql", source], _folder.Path, "SYSDBA", null, null, end.Token);
            while (!File.Exists(_folder.File("first.txt")) && !writing.IsCompleted) await Task.Delay(50, TestFolder.Cancel);
            await Task.Delay(1000, TestFolder.Cancel); // into one of the next
            if (writing.IsCompleted) Assert.Fail(string.Join('\n', (await writing).Output));
            await end.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);
        }
        const string rows = "select count(*) || ' rows, the last is ' || coalesce(max(id), 0) from t";
        File.Copy(source, _folder.File("copy.fdb")); // reading would tidy the source up
        var before = await _folder.Value(engine, _folder.File("copy.fdb"), rows);

        var result = await _folder.Upgrade(_folder.Options(source));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(before, await _folder.Value("5.0", result.Output!.Path, rows));
        Assert.Matches(@"^([1-9]\d*000) rows, the last is \1$", before); // whole transactions
    }

    [Fact]
    public void A_folder_in_use_or_of_somebody_else_is_never_removed()
    {
        using var work = new WorkArea(_folder.Path);
        Directory.CreateDirectory(_folder.File("fireupdater-01234567"));
        File.WriteAllText(_folder.File("fireupdater-01234567/precious.txt"), "mine");
        Directory.CreateDirectory(_folder.File("fireupdater-files"));
        File.WriteAllText(_folder.File("fireupdater-files/in-use"), "");

        Assert.Equal(0, WorkArea.RemoveLeftovers(_folder.Path, _ => false, out var _));

        Assert.True(Directory.Exists(work.Folder) && File.Exists(_folder.File("fireupdater-01234567/precious.txt")) && File.Exists(_folder.File("fireupdater-files/in-use")));
    }

    [Fact]
    public void What_an_engine_prints_itself_is_not_taken_for_an_answer()
    {
        Assert.Equal("Verify", WorkerProcess.Read("""{"Step":"Verify","Rows":3}""")?.Step);
        foreach (var line in new[] { "", "null", "{\"Step\":\"Ver", "internal gds software consistency check", "[1]", "\0" }) Assert.Null(WorkerProcess.Read(line));
    }

    /// <summary>Only the words are tested: a program that is really frozen would make every other Firebird program on the computer wait, and fail.</summary>
    [Fact]
    public void A_frozen_program_elsewhere_is_not_blamed_on_the_database()
    {
        Assert.Contains("did not answer", FirebirdException.Unanswered("gbak: ERROR:Timeout when waiting callback from other process.")!.Message);
        Assert.Contains("did not answer", FirebirdException.Unanswered("gbak: ERROR:Wait for shared memory initialization timed out.")!.Message);
        // Both are over in a moment.
        Assert.True(FirebirdException.IsBusyFile("Database is probably already opened by another engine instance in another Windows session"));
        Assert.True(FirebirdException.IsBusyFile("Shared memory area is probably already created by another engine instance in another Windows session"));
        Assert.True(FirebirdException.IsBusyMemory("operating system directive shmem_data->sh_mem_length_mapped is 0 failed\nThe operation completed successfully."));
        Assert.Null(FirebirdException.Unanswered("gbak: ERROR:table T is not defined"));
    }

    [Fact]
    public async Task An_engine_that_does_nothing_is_noticed()
    {
        // A worker waits for its request, and here none comes.
        using var idle = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "fireupdater.exe"), "__worker") { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true })!;
        var noticed = new TaskCompletionSource<string>();
        using (Running.Watch(idle, text => noticed.TrySetResult(text), TimeSpan.FromSeconds(1)))
            Assert.StartsWith(Running.NoSign, await noticed.Task.WaitAsync(TimeSpan.FromSeconds(30), TestFolder.Cancel));
        idle.Kill();

        // One that works is left in peace.
        using var busy = Process.Start(new ProcessStartInfo("powershell", ["-NoProfile", "-Command", "while ($true) {}"]) { CreateNoWindow = true })!;
        var wrong = false;
        using (Running.Watch(busy, _ => wrong = true, TimeSpan.FromSeconds(1))) await Task.Delay(3000, TestFolder.Cancel);
        busy.Kill();
        Assert.False(wrong);
    }

    [Fact]
    public void The_computer_stays_awake_during_a_run()
    {
        using (Running.KeepAwake())
        {
            Assert.Equal(0, CallNtPowerInformation(16, 0, 0, out var state, 4));
            Assert.Equal(1u, state & 1); // ES_SYSTEM_REQUIRED
        }
    }

    [System.Runtime.InteropServices.DllImport("powrprof")]
    private static extern int CallNtPowerInformation(int level, nint input, uint inputSize, out uint output, uint outputSize);

    private static int ParentOf(Process process)
    {
        try { return NtQueryInformationProcess(process.Handle, 0, out var information, System.Runtime.InteropServices.Marshal.SizeOf<BasicInformation>(), out _) == 0 ? (int)information.Parent : 0; }
        catch (InvalidOperationException) { return 0; }
        catch (System.ComponentModel.Win32Exception) { return 0; }
    }

    private struct BasicInformation
    {
        public nint Status, Block, Affinity, Priority, Id, Parent;
    }

    [System.Runtime.InteropServices.DllImport("ntdll")]
    private static extern int NtQueryInformationProcess(nint process, int kind, out BasicInformation information, int size, out int length);
}
