using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.Postgres.Stores;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// queue-csat-drops-template-choice (owner ruling 2026-12-09; spec csat "Per-queue CSAT settings", scenario "A stored
/// template id is cleared on upgrade"): migration 038 clears <c>queue_configs.csat_prompt_id</c> left by an older
/// release, keeps the column for a rollback, and leaves every other CSAT column and the loaded config as they were.
/// </summary>
[Trait("Category", "Integration")]
public sealed class QueueCsatTemplateChoiceMigrationTests : IClassFixture<ConversationClockFixture>
{
    private const string Migration038 = "038_QueueCsatDropsTemplateChoice.sql";

    private readonly ConversationClockFixture _fixture;

    public QueueCsatTemplateChoiceMigrationTests(ConversationClockFixture fixture) => _fixture = fixture;

    private static async Task<Queue> SaveQueueWithOldTemplateAsync(NpgsqlDataSource ds, string templateId)
    {
        var queue = new Queue
        {
            QueueId = EntityId.New(),
            TenantId = new TenantId($"t-{Guid.NewGuid():N}"),
            Name = "Support",
            CreatedAt = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero),
            Csat = new CsatConfig(true, "email", 30),
        };
        await new PostgresQueueStore(ds).SaveAsync(queue, CancellationToken.None);
        // What an older release wrote: the template id in the column this release no longer names.
        await using var cmd = ds.CreateCommand("UPDATE queue_configs SET csat_prompt_id = @Template WHERE queue_id = @Id");
        cmd.Parameters.Add(new NpgsqlParameter("Template", NpgsqlDbType.Text) { Value = templateId });
        cmd.Parameters.Add(new NpgsqlParameter("Id", NpgsqlDbType.Text) { Value = queue.QueueId.Value });
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        return queue;
    }

    private static async Task<string?> StoredTemplateAsync(NpgsqlDataSource ds, Queue queue)
    {
        await using var cmd = ds.CreateCommand("SELECT csat_prompt_id FROM queue_configs WHERE queue_id = @Id");
        cmd.Parameters.Add(new NpgsqlParameter("Id", NpgsqlDbType.Text) { Value = queue.QueueId.Value });
        return await cmd.ExecuteScalarAsync() as string;
    }

    [Fact]
    public async Task Migration038_ShouldClearTheTemplateAndKeepTheConfig_WhenAnOlderReleaseStoredOne()
    {
        var ds = await _fixture.CreateDatabaseBeforeAsync(Migration038);
        var queue = await SaveQueueWithOldTemplateAsync(ds, "tpl-old");

        await ConversationClockFixture.ApplyMigrationAsync(ds, Migration038);

        (await StoredTemplateAsync(ds, queue)).Should().BeNull();
        var loaded = await new PostgresQueueStore(ds).GetByIdAsync(queue.TenantId, queue.QueueId, CancellationToken.None);
        loaded!.Csat.Should().Be(new CsatConfig(true, "email", 30));
    }

    [Fact]
    public async Task Migration038_ShouldChangeNothing_WhenReapplied()
    {
        var ds = await _fixture.CreateDatabaseAsync();
        var queue = await SaveQueueWithOldTemplateAsync(ds, "tpl-rollback");

        await ConversationClockFixture.ApplyMigrationAsync(ds, Migration038);
        await ConversationClockFixture.ApplyMigrationAsync(ds, Migration038);

        (await StoredTemplateAsync(ds, queue)).Should().BeNull("the column stays for a rollback and holds no value");
        var loaded = await new PostgresQueueStore(ds).GetByIdAsync(queue.TenantId, queue.QueueId, CancellationToken.None);
        loaded!.Csat.Should().Be(new CsatConfig(true, "email", 30));
    }
}
