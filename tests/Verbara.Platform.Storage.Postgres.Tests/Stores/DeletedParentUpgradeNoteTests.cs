namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// The CHANGELOG prints the query that <see cref="PostgresTenantStoreChildrenTests"/> runs, and it and the offboarding
/// guide say how to delete a suspended tenant that owns agents. No database.
/// </summary>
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

    [Theory]
    [InlineData("CHANGELOG.md", "- **A tenant is deleted after its children.**", "\n- **")]
    [InlineData("docs/operations/licensed-agent-metering-upgrade.md", "## Tenant offboarding order", "\n## ")]
    public async Task DeleteGuide_ShouldSayToActivateFirst_WhenASuspendedTenantOwnsAgents(string file, string start, string end)
    {
        var text = (await File.ReadAllTextAsync(RepositoryFile(file))).ReplaceLineEndings("\n");
        var from = text.IndexOf(start, StringComparison.Ordinal);
        from.Should().BeGreaterThanOrEqualTo(0, $"{file} has the section");
        var section = text[from..text.IndexOf(end, from + start.Length, StringComparison.Ordinal)];

        section.Should().Contain("`POST /api/v1/management/tenants/{id}/activate`")
            .And.Contain("`Suspended`").And.Contain("`PendingDeletion`");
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
