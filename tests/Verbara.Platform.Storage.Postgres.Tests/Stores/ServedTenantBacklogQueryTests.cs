using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Sdk.Pro.MultiTenant;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// tenants-with-a-payment-warning-are-served task 3.1 (design, Migration Plan): the upgrade note's query, read from the
/// CHANGELOG and run in a read-only transaction on the migrated schema of the pinned PostgreSQL 18, counts what the first
/// passes abandon or close in the tenants at <c>Warning</c> and <c>Degraded</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ServedTenantBacklogQueryTests(PinnedPostgres18MigrationsFixture fixture, ITestOutputHelper output)
    : IClassFixture<PinnedPostgres18MigrationsFixture>
{
    /// <summary>Whole seconds, so a stored time compares equal to the one written.</summary>
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private static readonly DateTimeOffset TwoDaysAgo = Now.AddDays(-2);
    private static readonly DateTimeOffset TenMinutesAgo = Now.AddMinutes(-10);

    private readonly PostgresTenantStore _tenants = new(fixture.DataSource);
    private readonly PostgresConversationStore _conversations = new(fixture.DataSource);

    [Fact]
    public async Task UpgradeNoteQuery_ShouldCountOnlyExpiredWorkOfTenantsWithAPaymentWarning_WhenEveryKindIsStored()
    {
        await TenantAsync("warning", TenantStatus.Warning);
        await SaveAsync("warning", ConversationState.Queued, ChannelType.WebChat, TwoDaysAgo);
        await SaveAsync("warning", ConversationState.Queued, ChannelType.WhatsApp, TenMinutesAgo);
        await SaveAsync("warning", ConversationState.Offered, ChannelType.Email, TenMinutesAgo);
        await SaveAsync("warning", ConversationState.WrapUp, ChannelType.WebChat, TwoDaysAgo, updatedAt: TenMinutesAgo);
        await SaveAsync("warning", ConversationState.WrapUp, ChannelType.Sms, TenMinutesAgo);
        await SaveAsync("warning", ConversationState.WrapUp, ChannelType.Voice, TenMinutesAgo, updatedAt: TenMinutesAgo);

        // Not expired, or in a state the query does not count.
        await SaveAsync("warning", ConversationState.Queued, ChannelType.WebChat, Now);
        await SaveAsync("warning", ConversationState.Offered, ChannelType.WebChat, Now);
        await SaveAsync("warning", ConversationState.WrapUp, ChannelType.WebChat, TwoDaysAgo, updatedAt: Now);
        await SaveAsync("warning", ConversationState.Active, ChannelType.WebChat, TwoDaysAgo, updatedAt: TwoDaysAgo);
        await SaveAsync("warning", ConversationState.Closed, ChannelType.WebChat, TwoDaysAgo, updatedAt: TwoDaysAgo);

        await TenantAsync("degraded", TenantStatus.Degraded);
        await SaveAsync("degraded", ConversationState.Queued, ChannelType.Voice, TenMinutesAgo);

        foreach (var status in new[]
                 {
                     TenantStatus.Active, TenantStatus.Suspended, TenantStatus.PendingDeletion, TenantStatus.Deleted,
                 })
        {
            var tenant = $"other-{status}";
            await TenantAsync(tenant, status);
            await SaveAsync(tenant, ConversationState.Queued, ChannelType.WebChat, TwoDaysAgo);
            await SaveAsync(tenant, ConversationState.WrapUp, ChannelType.WebChat, TwoDaysAgo, updatedAt: TwoDaysAgo);
        }

        (await RunAsync(await UpgradeNoteQueryAsync())).Should().BeEquivalentTo(new Row[]
        {
            new("degraded", ConversationState.Queued, IsVoice: true, 1, TenMinutesAgo),
            new("warning", ConversationState.Queued, IsVoice: false, 2, TwoDaysAgo),
            new("warning", ConversationState.Offered, IsVoice: false, 1, TenMinutesAgo),
            new("warning", ConversationState.WrapUp, IsVoice: false, 2, TwoDaysAgo),
            new("warning", ConversationState.WrapUp, IsVoice: true, 1, TenMinutesAgo),
        });
    }

    private sealed record Row(string Tenant, ConversationState State, bool IsVoice, long Conversations, DateTimeOffset Oldest);

    /// <summary>The one SQL block of the CHANGELOG that reads the tenants at Warning (3) and Degraded (4).</summary>
    private static async Task<string> UpgradeNoteQueryAsync()
    {
        const string fence = "```sql\n";
        var changelog = (await File.ReadAllTextAsync(RepositoryFile("CHANGELOG.md"))).ReplaceLineEndings("\n");
        return changelog.Split(fence).Skip(1)
            .Select(block => block[..block.IndexOf("```", StringComparison.Ordinal)])
            .Single(sql => sql.Contains("t.status IN (3, 4)", StringComparison.Ordinal));
    }

    private async Task<List<Row>> RunAsync(string query)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SET TRANSACTION READ ONLY";
        await command.ExecuteNonQueryAsync();

        command.CommandText = query;
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new Row(
                reader.GetString(0),
                (ConversationState)reader.GetInt32(1),
                reader.GetBoolean(2),
                reader.GetInt64(3),
                reader.GetFieldValue<DateTimeOffset>(4)));
        }

        rows.ForEach(row => output.WriteLine(row.ToString()));
        return rows;
    }

    private async Task TenantAsync(string id, TenantStatus status) =>
        await _tenants.UpsertAsync(new Tenant { TenantId = id, Name = id, Status = status });

    private async Task SaveAsync(
        string tenant, ConversationState state, ChannelType channel, DateTimeOffset createdAt, DateTimeOffset? updatedAt = null) =>
        await _conversations.SaveAsync(
            new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = new TenantId(tenant),
                ContactId = EntityId.New(),
                Channel = channel,
                State = state,
                CreatedAt = createdAt,
                UpdatedAt = updatedAt,
            },
            CancellationToken.None);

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
