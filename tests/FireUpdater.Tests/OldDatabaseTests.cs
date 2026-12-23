namespace FireUpdater.Tests;

/// <summary>The promise of the program, for each target. One class per target, because classes run side by side.</summary>
public abstract class OldDatabaseTests(string target) : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose()
    {
        _folder.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("fb20-clean"), InlineData("fb21-clean"), InlineData("fb21-employee"), InlineData("fb20-dialect1"), InlineData("fb20-reserved")]
    public async Task Old_databases_reach_every_version_identical(string fixture)
    {
        var source = _folder.Fixture(fixture);
        var before = TestFolder.Hash(source);

        var result = await _folder.Upgrade(_folder.Options(source, target));

        Assert.True(result.Verified, UpgradeTests.Describe(result));
        Assert.Equal(before, TestFolder.Hash(source));
        Assert.Equal(target, HeaderPage.Read(result.Output!.Path).Version);
        Assert.Equal([$"{fixture}.fb{target.Replace(".", "")}.fdb", $"{fixture}.fdb"], _folder.Contents);
    }
}

public sealed class OldDatabasesTo30Tests() : OldDatabaseTests("3.0");

public sealed class OldDatabasesTo40Tests() : OldDatabaseTests("4.0");

public sealed class OldDatabasesTo50Tests() : OldDatabaseTests("5.0");
