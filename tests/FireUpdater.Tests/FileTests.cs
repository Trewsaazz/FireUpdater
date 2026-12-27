using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using FireUpdater.Terminal;

namespace FireUpdater.Tests;

/// <summary>Disks, folders and files that are not as usual.</summary>
public sealed class FileTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static Task<(int Code, string Output)> Start(string program, params string[] arguments) => StartIn(null, program, arguments);

    private static async Task<(int Code, string Output)> StartIn(string? temporary, string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, CreateNoWindow = true };
        if (temporary is not null) (info.Environment["TMP"], info.Environment["TEMP"]) = (temporary, temporary);
        using var process = Process.Start(info)!;
        process.StandardInput.Close();
        var (output, errors) = (process.StandardOutput.ReadToEndAsync(TestFolder.Cancel), process.StandardError.ReadToEndAsync(TestFolder.Cancel));
        await process.WaitForExitAsync(TestFolder.Cancel);
        return (process.ExitCode, await output + await errors);
    }

    private static readonly string Program = Path.Combine(AppContext.BaseDirectory, "fireupdater.exe");

    [Fact]
    public async Task A_result_that_was_not_identical_is_noticed_at_once()
    {
        var source = _folder.Fixture("fb20-clean");
        await File.WriteAllTextAsync(_folder.File("fb20-clean.fb50.not-identical.fdb"), "mine", TestFolder.Cancel);

        var error = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(_folder.Options(source)));

        Assert.Contains("already exists", error.Message);
        Assert.Empty(_folder.Steps);
    }

    [Fact]
    public async Task Temporary_files_can_be_on_another_disk()
    {
        var source = _folder.Fixture("fb20-clean");
        Directory.CreateDirectory(_folder.File("other"));
        var letter = "ZYXWVUTSRQPONMLKJIH".First(letter => !Directory.Exists($"{letter}:\\"));
        await Start("subst.exe", $"{letter}:", _folder.File("other"));
        try
        {
            using (var work = new WorkArea($"{letter}:\\")) Assert.False(work.IsOnSameDisk(_folder.Path));

            var result = await _folder.Upgrade(_folder.Options(source) with { WorkFolder = $"{letter}:\\" });

            Assert.True(result.Verified, UpgradeTests.Describe(result));
            Assert.Equal("5.0", HeaderPage.Read(_folder.File("fb20-clean.fb50.fdb")).Version);
            Assert.Equal(["fb20-clean.fb50.fdb", "fb20-clean.fdb", "other"], _folder.Contents);
            Assert.Empty(Directory.EnumerateFileSystemEntries(_folder.File("other")));
        }
        finally { await Start("subst.exe", $"{letter}:", "/D"); }
    }

    /// <summary>A file that may not be read, a folder that may not be written, and in both cases nothing is left behind.</summary>
    [Fact]
    public async Task A_missing_permission_is_named()
    {
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var closed = new DirectoryInfo(_folder.File("closed"));
        closed.Create();
        var secret = new FileInfo(_folder.Fixture("fb20-clean", "secret.fdb"));
        var open = _folder.Fixture("fb20-clean");
        var (folderRights, fileRights) = (closed.GetAccessControl(), secret.GetAccessControl());
        var noWriting = new FileSystemAccessRule(user, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories, AccessControlType.Deny);
        var noReading = new FileSystemAccessRule(user, FileSystemRights.ReadData, AccessControlType.Deny);
        folderRights.AddAccessRule(noWriting);
        fileRights.AddAccessRule(noReading);
        closed.SetAccessControl(folderRights);
        secret.SetAccessControl(fileRights);
        try
        {
            var (code, output) = await Start(Program, "upgrade", secret.FullName);
            Assert.Equal(ExitCodes.Failed, code);
            Assert.Contains("There is no permission to read", output);
            Directory.CreateDirectory(_folder.File("work"));
            foreach (var arguments in (string[][])[["--out", closed.FullName], ["--work", closed.FullName], ["--out", closed.FullName, "--work", _folder.File("work")]])
            {
                (code, output) = await Start(Program, ["upgrade", open, .. arguments]);
                Assert.Equal(ExitCodes.Failed, code);
                Assert.Contains("There is no permission to write in", output);
                Assert.Contains("Choose another folder with --out or --work.", output);
                Assert.DoesNotContain("Read ", output); // heard before the work
            }
        }
        finally
        {
            folderRights.RemoveAccessRule(noWriting);
            fileRights.RemoveAccessRule(noReading);
            closed.SetAccessControl(folderRights);
            secret.SetAccessControl(fileRights);
        }
        Assert.Equal(["closed", "fb20-clean.fdb", "secret.fdb", "work"], _folder.Contents);
        Assert.Empty(closed.EnumerateFileSystemInfos());
    }

    [Fact]
    public void Too_little_space_says_where_and_how_much()
    {
        var error = Assert.Throws<UserException>(() => WorkArea.RequireSpace(_folder.Path, 1L << 60, "--out"));
        Assert.Contains(Path.GetPathRoot(_folder.Path)!, error.Message);
        Assert.Contains("--out", error.Advice);
    }

    [Fact]
    public async Task A_network_folder_works_like_any_other()
    {
        var share = $@"\\localhost\{_folder.Path[0]}$\{_folder.Path[3..]}";
        Assert.SkipUnless(Directory.Exists(share), "The disks of this computer are not shared.");
        _folder.Fixture("fb20-clean");

        var (code, output) = await Start(Program, "upgrade", Path.Combine(share, "fb20-clean.fdb"));

        Assert.True(code == ExitCodes.Done, output);
        Assert.Equal(["fb20-clean.fb50.fdb", "fb20-clean.fb50.report.html", "fb20-clean.fb50.report.json", "fb20-clean.fdb"], _folder.Contents);
        var work = await Assert.ThrowsAsync<UserException>(() => _folder.Upgrade(_folder.Options(_folder.File("fb20-clean.fdb"), "4.0") with { WorkFolder = share }));
        Assert.Contains("Firebird cannot work in", work.Message);
    }

    [Theory]
    [InlineData(230), InlineData(300)]
    public async Task A_long_or_foreign_path_works_like_any_other(int length)
    {
        var folder = _folder.Path;
        while (folder.Length < length) folder = Path.Combine(folder, "Ω漢😀" + new string('x', Math.Min(60, Math.Max(1, length - folder.Length - 5))));
        Directory.CreateDirectory(folder);
        File.Move(_folder.Fixture("fb20-clean"), Path.Combine(folder, "sales Ω.fdb"));

        var (code, output) = await Start(Program, "upgrade", Path.Combine(folder, "sales Ω.fdb"));

        Assert.True(code == ExitCodes.Done, output);
        Assert.Equal(["sales Ω.fb50.fdb", "sales Ω.fb50.report.html", "sales Ω.fb50.report.json", "sales Ω.fdb"], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    /// <summary>As when the name of the user has letters that this Windows has no code for.</summary>
    [Fact]
    public async Task A_temporary_folder_that_Firebird_cannot_use_is_no_problem()
    {
        var temporary = Directory.CreateDirectory(_folder.File("Ω漢😀")).FullName;
        var source = _folder.Fixture("fb20-clean", "Ω漢😀/a.fdb");

        var (code, output) = await StartIn(temporary, Program, "upgrade", source);
        Assert.True(code == ExitCodes.Done, output);
        (code, output) = await StartIn(temporary, Program, "verify", source, Path.Combine(temporary, "a.fb50.fdb"));
        Assert.True(code == ExitCodes.Done, output);

        Assert.Equal(["a.fb50.fdb", "a.fb50.report.html", "a.fb50.report.json", "a.fdb"], Directory.EnumerateFileSystemEntries(temporary).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        // The same people may read the result as any other file there.
        static string Access(string file) => new FileInfo(file).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        await File.WriteAllTextAsync(Path.Combine(temporary, "other.txt"), "", TestFolder.Cancel);
        Assert.Equal(Access(Path.Combine(temporary, "other.txt")), Access(Path.Combine(temporary, "a.fb50.fdb")));
    }

    /// <summary>As on a disk that is read-only. The working copy has to lose that mark, or nothing in it could be corrected.</summary>
    [Fact]
    public async Task A_write_protected_source_is_repaired_in_its_copy()
    {
        var source = _folder.Fixture("fb20-accents");
        File.SetAttributes(source, FileAttributes.ReadOnly);
        try
        {
            var result = await _folder.Upgrade(_folder.Options(source) with { NameCharset = "WIN1252" });

            Assert.True(result.Verified, UpgradeTests.Describe(result));
            Assert.NotEmpty(result.Repairs);
            Assert.True(File.GetAttributes(source).HasFlag(FileAttributes.ReadOnly));
            Assert.False(File.GetAttributes(result.Output!.Path).HasFlag(FileAttributes.ReadOnly));
        }
        finally { File.SetAttributes(source, FileAttributes.Normal); }
    }

    [Fact]
    public async Task A_report_never_replaces_another_and_never_spoils_the_upgrade()
    {
        var source = _folder.Fixture("fb20-clean");
        await File.WriteAllTextAsync(_folder.File("fb20-clean.fb50.report.html"), "mine", TestFolder.Cancel);
        var (code, output) = await Start(Program, "upgrade", source);
        Assert.Equal(ExitCodes.Done, code);
        Assert.Equal("mine", await File.ReadAllTextAsync(_folder.File("fb20-clean.fb50.report.html"), TestFolder.Cancel));
        Assert.Contains(_folder.File("fb20-clean.fb50-2.report.html"), output);

        // A folder in the way of the page: it goes to the temporary folder instead.
        Directory.CreateDirectory(_folder.File("fb20-clean.fb40.report.html"));
        (code, output) = await Start(Program, "upgrade", source, "--to", "4.0");
        Assert.True(code == ExitCodes.Done, output);
        var report = output.Split('\n').Single(line => line.Contains("  Report ")).Replace("  Report ", "").Trim();
        Assert.StartsWith(Path.GetTempPath(), report);
        Assert.Contains("every row is identical", await File.ReadAllTextAsync(report, TestFolder.Cancel));
        File.Delete(report);
        File.Delete(Path.ChangeExtension(report, ".json"));
    }

    [Fact]
    public async Task A_file_without_permission_does_not_stop_the_others()
    {
        Directory.CreateDirectory(_folder.File("in"));
        _folder.Fixture("fb20-clean", "in/b.fdb");
        var secret = new FileInfo(_folder.Fixture("fb20-clean", "in/a.fdb"));
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var access = secret.GetAccessControl();
        access.AddAccessRule(rule);
        secret.SetAccessControl(access);
        try
        {
            var (code, output) = await Start(Program, "check", _folder.File("in"));

            Assert.Equal(ExitCodes.Failed, code);
            Assert.Contains("can be upgraded", output);
            Assert.Contains("Outcome", output);
        }
        finally
        {
            access.RemoveAccessRule(rule);
            secret.SetAccessControl(access);
        }
    }

    [Fact]
    public void A_folder_run_skips_what_this_program_made()
    {
        foreach (var name in new[] { "a.fdb", "a.fb40.fdb", "a.fb50.fdb", "a.fb50.not-identical.fdb", "alone.fb40.fdb", "b.GDB", "fireupdater-0123abcd/source.fdb", "fireupdater-files/c.fdb", "deep/fireupdater-0123abcd/source.fdb", "deep/d.ib", "text.txt" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_folder.File(name))!);
            File.WriteAllText(_folder.File(name), "");
        }

        var found = FolderRun.Find(_folder.Path, ".fb50").Select(file => Path.GetRelativePath(_folder.Path, file).Replace('\\', '/'));

        Assert.Equal(["a.fdb", "alone.fb40.fdb", "b.GDB", "deep/d.ib", "fireupdater-files/c.fdb"], found.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Several_dropped_files_are_all_taken()
    {
        var (first, second) = (_folder.Fixture("fb20-clean"), _folder.Fixture("fb21-clean"));

        // There is no keyboard here to choose the version, so it can only get as far as the question.
        var (_, output) = await Start(Program, first, second);
        Assert.DoesNotContain("Unknown command", output);
        Assert.Contains("a question to answer", output);

        Assert.Equal(ExitCodes.Done, await FolderRun.Run([first, second], null, _folder.Options(first), checkOnly: false, _folder, TestFolder.Cancel));
        Assert.True(File.Exists(_folder.File("fb20-clean.fb50.fdb")) && File.Exists(_folder.File("fb21-clean.fb50.fdb")));
    }

    [Fact]
    public async Task A_program_that_a_virus_scanner_removed_is_named()
    {
        foreach (var folder in (string[])["", "engines/2.5", "engines/5.0"])
        {
            var from = Path.Combine(AppContext.BaseDirectory, folder);
            foreach (var file in Directory.EnumerateFiles(from, "*", folder == "" ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories))
            {
                var to = Path.Combine(_folder.File("app"), folder, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
            }
        }
        _folder.Fixture("fb20-clean");
        async Task<string> Check()
        {
            var (code, output) = await Start(_folder.File("app/fireupdater.exe"), "check", _folder.File("fb20-clean.fdb"));
            Assert.True(code == (output.Contains("can be upgraded") ? ExitCodes.Done : ExitCodes.Failed), output);
            return output;
        }
        Assert.Contains("can be upgraded", await Check()); // the engines that this database does not need may be missing

        // Another Firebird on the computer can have a file with that name, which Windows would take.
        foreach (var file in (string[])[@"5.0\gbak.exe", @"5.0\fbclient.dll", @"5.0\plugins\engine13.dll", @"2.5\fbembed.dll", @"2.5\intl\fbintl.dll"])
        {
            var path = _folder.File(@"app\engines\" + file);
            File.Move(path, path + ".away");
            Assert.Contains($"{path} is missing", await Check());
            await File.WriteAllTextAsync(path, "half", TestFolder.Cancel);
            Assert.Contains($"{path} is not whole", await Check());
            File.Move(path + ".away", path, overwrite: true);
        }
        await File.AppendAllTextAsync(_folder.File("app/engines/5.0/firebird.conf"), "# a remark of the user\n", TestFolder.Cancel);
        Assert.Contains("can be upgraded", await Check());
    }
}
