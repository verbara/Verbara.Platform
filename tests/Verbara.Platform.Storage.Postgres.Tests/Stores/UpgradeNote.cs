namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>The queries the CHANGELOG gives an operator to run at an upgrade.</summary>
internal static class UpgradeNote
{
    /// <summary>Whether the CHANGELOG prints <paramref name="query"/> as a SQL block, indented under its bullet.</summary>
    public static async Task<bool> CarriesAsync(string query)
    {
        var changelog = await File.ReadAllTextAsync(RepositoryFile("CHANGELOG.md"));

        return changelog.ReplaceLineEndings("\n").Replace("\n  ", "\n", StringComparison.Ordinal)
            .Contains($"```sql\n{query.ReplaceLineEndings("\n")}\n```", StringComparison.Ordinal);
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
