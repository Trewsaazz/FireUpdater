using System.Diagnostics;

namespace FireUpdater.Tests;

/// <summary>A small disk of its own, filled up at the start of each step. Making one takes an administrator, as on build servers.</summary>
public sealed class DiskFullTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly string _disk, _image;

    public DiskFullTests()
    {
        (_disk, _image) = (_folder.File("disk"), _folder.File("disk.vhd"));
        if (!Environment.IsPrivilegedProcess) return;
        Directory.CreateDirectory(_disk);
        DiskPart($"create vdisk file=\"{_image}\" maximum=100\nselect vdisk file=\"{_image}\"\nattach vdisk\ncreate partition primary\nformat fs=ntfs quick\nassign mount=\"{_disk}\"");
    }

    public void Dispose()
    {
        if (File.Exists(_image)) DiskPart($"select vdisk file=\"{_image}\"\ndetach vdisk");
        _folder.Dispose();
    }

    private void DiskPart(string script)
    {
        File.WriteAllText(_folder.File("diskpart.txt"), script);
        using var process = Process.Start(new ProcessStartInfo("diskpart", ["/s", _folder.File("diskpart.txt")]) { RedirectStandardOutput = true, CreateNoWindow = true })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output);
    }

    [Fact]
    public async Task A_full_disk_is_named_and_leaves_nothing_half_done()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Only an administrator can make a small disk.");
        var source = _folder.Fixture("fb21-employee");
        var hash = TestFolder.Hash(source);
        var output = Path.Combine(_disk, "result.fdb");
        var filler = Path.Combine(_disk, "filler");
        var failures = new List<string>();

        foreach (var step in new[] { "Copy", "Read", "Check", "Convert", "Repair", "Verify" })
        {
            string outcome;
            try
            {
                var result = await new Upgrader(_folder.Options(source) with { Output = new Location(null, output) }, new Filling(step, filler)).Upgrade(TestFolder.Cancel);
                outcome = result.Verified ? "" : UpgradeTests.Describe(result);
            }
            catch (Exception error) when (error is UserException or FirebirdException or IOException) { outcome = $"{error.Message} {(error as UserException)?.Advice}"; }

            File.Delete(filler);
            var left = Directory.EnumerateFileSystemEntries(_disk).Select(Path.GetFileName).Where(name => name != "System Volume Information").ToList();
            // Reading needs no space, and the last steps hardly any, so they may go through. Then the result has to be whole.
            if (outcome == "" ? !left.SequenceEqual(["result.fdb"]) : left.Count > 0) failures.Add($"{step}: leaves {string.Join(", ", left)}");
            if (outcome == "" && step is "Copy" or "Check" or "Convert") failures.Add($"{step}: went through without space");
            if (outcome != "" && !outcome.Contains("space", StringComparison.OrdinalIgnoreCase) && !outcome.Contains("disk is full", StringComparison.Ordinal)) failures.Add($"{step}: does not name the reason: {outcome}");
            if (outcome == "") Assert.Equal("5", (await _folder.Value("5.0", output, "select rdb$get_context('SYSTEM', 'ENGINE_VERSION') from rdb$database"))[..1]);
            File.Delete(output);
            Assert.Equal(hash, TestFolder.Hash(source));
        }

        Assert.Empty(failures);
    }

    private sealed class Filling(string at, string filler) : IProgressView
    {
        public void Begin(string step)
        {
            if (step != at) return;
            using var file = new FileStream(filler, FileMode.Create);
            // In ever smaller pieces, until not even 4 KB are left.
            for (long piece = 64 << 20; piece >= 4096;)
                try { file.SetLength(file.Length + piece); }
                catch (IOException) { piece /= 2; }
        }

        public void Detail(string text, double done) { }

        public void End(string summary) { }
    }
}
