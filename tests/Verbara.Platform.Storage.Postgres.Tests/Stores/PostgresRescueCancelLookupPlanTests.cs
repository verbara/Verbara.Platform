using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Stores;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// rescue-callback-follow-ups task 1.4: the plan of the rescue's cancel lookup
/// (<see cref="PostgresConversationStore.FindOpenOutsideRescueChainSql"/>) for a contact with 50 conversations among 10,000 of
/// other contacts. It must read the contact's rows through <c>idx_conversations_contact</c>. The plan is written to the output.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRescueCancelLookupPlanTests(ConversationClockFixture fixture, ITestOutputHelper output)
    : IClassFixture<ConversationClockFixture>
{
    private static readonly TenantId Tenant = new("t-rescue-plan");
    private const string Contact = "contact-rescue-plan";

    [Fact]
    public async Task FindOpenOutsideRescueChain_ShouldReadTheContactsIndex_WhenOtherContactsHoldMostRows()
    {
        var ds = await fixture.CreateDatabaseAsync();
        await ConversationClockFixture.ExecuteAsync(ds,
            "INSERT INTO conversations (conversation_id, tenant_id, contact_id, channel, state, metadata, created_at) " +
            "SELECT 'other-' || g, @T, 'contact-other-' || g, 1, 50, '{}'::jsonb, now() - make_interval(hours => g) " +
            "FROM generate_series(1, 10000) g",
            Parameter("T", Tenant.Value));
        await ConversationClockFixture.ExecuteAsync(ds,
            "INSERT INTO conversations (conversation_id, tenant_id, contact_id, channel, state, metadata, created_at) " +
            "SELECT 'conv-' || g, @T, @C, 0, 20, '{\"agentLegAbnormal\":\"false\"}'::jsonb, now() - make_interval(hours => g) " +
            "FROM generate_series(1, 50) g",
            Parameter("T", Tenant.Value), Parameter("C", Contact));
        await ConversationClockFixture.ExecuteAsync(ds, "ANALYZE conversations");

        await using var explain = ds.CreateCommand(
            "EXPLAIN (ANALYZE, BUFFERS) " + PostgresConversationStore.FindOpenOutsideRescueChainSql);
        PostgresConversationStore.BindFindOpenOutsideRescueChain(
            explain.Parameters, Tenant, EntityId.From(Contact), EntityId.From("conv-50"), DateTimeOffset.UtcNow - TimeSpan.FromHours(10));
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(0));
        }

        plan.ForEach(output.WriteLine);
        plan.Should().Contain(line => line.Contains("idx_conversations_contact", StringComparison.Ordinal));
        plan.Should().NotContain(line => line.Contains("Seq Scan", StringComparison.Ordinal));
    }

    private static NpgsqlParameter Parameter(string name, string value) => new(name, NpgsqlDbType.Text) { Value = value };
}
