namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>The CHANGELOG prints the query that <see cref="PostgresTenantStoreChildrenTests"/> runs. No database.</summary>
public sealed class DeletedParentUpgradeNoteTests
{
    [Fact]
    public async Task UpgradeNote_ShouldCarryTheTestedQuery_WhenTheChangelogIsRead()
    {
        var changelog = await File.ReadAllTextAsync(RepositoryFile("CHANGELOG.md"));

        // There the query is indented under its bullet
        changelog.ReplaceLineEndings("\n").Replace("\n  ", "\n", StringComparison.Ordinal)
            .Contains(
                $"```sql\n{PostgresTenantStoreChildrenTests.UpgradeNoteQuery.ReplaceLineEndings("\n")}\n```",
                StringComparison.Ordinal)
            .Should().BeTrue("the upgrade note carries the tested query");
    }

    private static string RepositoryFile(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Join(directory.FullName, name);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"No {name} above {AppContext.BaseDirectory}.");
    }
}
