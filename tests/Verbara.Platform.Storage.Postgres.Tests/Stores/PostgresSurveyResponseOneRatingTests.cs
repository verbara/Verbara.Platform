using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// <see cref="SurveyResponseOneRatingContract"/> against <see cref="PostgresSurveyResponseStore"/> on a real Postgres (a
/// fresh database per test, every migration applied), plus what only Postgres has: two captures whose transactions
/// overlap, and migration 037 over a database that already holds repeated webchat and voice ratings
/// (csat-reaches-the-customer task 2.7, design D-one-rating, Platform #703).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresSurveyResponseOneRatingTests : SurveyResponseOneRatingContract, IClassFixture<ConversationClockFixture>
{
    private const string Migration037 = "037_SurveyResponseOneRatingPerConversation.sql";
    private const string UniqueIndex = "ux_survey_resp_one_rating";

    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly ConversationClockFixture _fixture;

    public PostgresSurveyResponseOneRatingTests(ConversationClockFixture fixture) => _fixture = fixture;

    protected override async Task<ISurveyResponseStore> NewStoreAsync() =>
        new PostgresSurveyResponseStore(await _fixture.CreateDatabaseAsync());

    private static async Task InsertRawAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, string tenant, string responseId, string conversationId, string channel,
        int rating, DateTimeOffset capturedAt)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO survey_responses (response_id, survey_id, tenant_id, conversation_id, contact_id, answers, " +
            "submitted_at, channel, queue_name, rating, captured_at) VALUES (@ResponseId, 'srv-1', @TenantId, " +
            "@ConversationId, @ConversationId, '[]'::jsonb, @CapturedAt, @Channel, 'support', @Rating, @CapturedAt)",
            conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter("ResponseId", responseId));
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", tenant));
        cmd.Parameters.Add(new NpgsqlParameter("ConversationId", conversationId));
        cmd.Parameters.Add(new NpgsqlParameter("Channel", channel));
        cmd.Parameters.Add(new NpgsqlParameter("Rating", rating));
        cmd.Parameters.Add(new NpgsqlParameter("CapturedAt", NpgsqlDbType.TimestampTz) { Value = capturedAt });
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task InsertRawAsync(
        NpgsqlDataSource ds, string tenant, string responseId, string conversationId, string channel, int rating,
        DateTimeOffset capturedAt)
    {
        await using var conn = await ds.OpenConnectionAsync();
        await InsertRawAsync(conn, null, tenant, responseId, conversationId, channel, rating, capturedAt);
    }

    private static async Task<List<string>> ResponseIdsAsync(NpgsqlDataSource ds)
    {
        var ids = new List<string>();
        await using var cmd = ds.CreateCommand("SELECT response_id FROM survey_responses ORDER BY response_id");
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetString(0));
        return ids;
    }

    private static async Task<string?> IndexDefinitionAsync(NpgsqlDataSource ds, string name) =>
        (string?)await ConversationClockFixture.ScalarAsync(ds,
            "SELECT indexdef FROM pg_indexes WHERE indexname = @Name", new NpgsqlParameter("Name", name));

    [Theory]
    [InlineData("webchat")]
    [InlineData("voice")]
    public async Task SaveAsync_ShouldStoreNothing_WhenItRunsWhileAnotherCaptureOfTheKeyIsUncommitted(string channel)
    {
        // The race window held open: the first capture's transaction has inserted the key and not committed when the
        // second capture arrives. With the key, the second waits for the first and then stores nothing; without it,
        // both rows are stored whatever the timing.
        var ds = await _fixture.CreateDatabaseAsync();
        var store = new PostgresSurveyResponseStore(ds);

        await using var conn = await ds.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await InsertRawAsync(conn, tx, Tenant.Value, "r-first", "conv-703", channel, 5, T0);

        var second = Task.Run(() => store.SaveAsync(Capture(channel, 1, secondsLater: 60), CancellationToken.None));
        await WaitUntilBlockedOrDoneAsync(ds, second);
        await tx.CommitAsync();

        (await second).Should().BeFalse("the first capture holds the key");
        (await ResponseIdsAsync(ds)).Should().Equal("r-first");
    }

    /// <summary>
    /// Returns once <paramref name="second"/> has finished or another session of this database waits on a lock (the
    /// second insert queued behind the first capture's uncommitted key), bounded by ten seconds.
    /// </summary>
    private static async Task WaitUntilBlockedOrDoneAsync(NpgsqlDataSource ds, Task second)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!second.IsCompleted && DateTimeOffset.UtcNow < deadline)
        {
            var waiting = (long)(await ConversationClockFixture.ScalarAsync(ds,
                "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"))!;
            if (waiting > 0)
                return;
            await Task.Delay(20); // fence-allow: LOOP-DRIVER — bounded poll on pg_stat_activity, which raises no signal of its own
        }

        second.IsCompleted.Should().BeTrue("the second capture either queued behind the first or finished within ten seconds");
    }

    [Fact]
    public async Task Migration037_ShouldKeepTheFirstRatingOfEachKey_WhenRunOnADatabaseThatHoldsSeveral()
    {
        var ds = await _fixture.CreateDatabaseBeforeAsync(Migration037);
        // Three webchat ratings of one conversation (r-w2 first by time, though not first by id), two voice ratings
        // captured at the same instant, the same conversation by webchat in another tenant, a webchat rating of
        // another conversation, and one email rating (already one per key since 035).
        await InsertRawAsync(ds, "t-a", "r-w1", "conv-1", "webchat", 2, T0.AddMinutes(3));
        await InsertRawAsync(ds, "t-a", "r-w2", "conv-1", "webchat", 5, T0);
        await InsertRawAsync(ds, "t-a", "r-w3", "conv-1", "webchat", 1, T0.AddMinutes(9));
        await InsertRawAsync(ds, "t-a", "r-v2", "conv-2", "voice", 4, T0);
        await InsertRawAsync(ds, "t-a", "r-v1", "conv-2", "voice", 3, T0);
        await InsertRawAsync(ds, "t-b", "r-b1", "conv-1", "webchat", 3, T0.AddMinutes(1));
        await InsertRawAsync(ds, "t-a", "r-o1", "conv-3", "webchat", 4, T0.AddMinutes(1));
        await InsertRawAsync(ds, "t-a", "r-e1", "conv-1", "email", 4, T0.AddMinutes(1));

        await ConversationClockFixture.ApplyMigrationAsync(ds, Migration037);

        // Earliest capture kept; on a tie the lower response id.
        (await ResponseIdsAsync(ds)).Should().Equal("r-b1", "r-e1", "r-o1", "r-v1", "r-w2");
        (await IndexDefinitionAsync(ds, UniqueIndex)).Should()
            .Contain("UNIQUE").And.Contain("(tenant_id, conversation_id, survey_id, channel)")
            .And.Contain("'email'").And.Contain("'sms'").And.Contain("'webchat'").And.Contain("'voice'");
        (await IndexDefinitionAsync(ds, "ux_survey_resp_one_per_dispatch")).Should().BeNull("037 widens 035's key into one");
    }

    [Fact]
    public async Task Migration037_ShouldChangeNothing_WhenReapplied()
    {
        var ds = await _fixture.CreateDatabaseAsync();
        var store = new PostgresSurveyResponseStore(ds);
        foreach (var channel in new[] { "email", "sms", "webchat", "voice" })
            (await store.SaveAsync(Capture(channel, 4), CancellationToken.None)).Should().BeTrue();
        var before = await ResponseIdsAsync(ds);
        var indexBefore = await IndexDefinitionAsync(ds, UniqueIndex);

        await ConversationClockFixture.ApplyMigrationAsync(ds, Migration037);

        (await ResponseIdsAsync(ds)).Should().Equal(before);
        (await IndexDefinitionAsync(ds, UniqueIndex)).Should().NotBeNull().And.Be(indexBefore);
        foreach (var channel in new[] { "email", "sms", "webchat", "voice" })
            (await store.SaveAsync(Capture(channel, 1, secondsLater: 60), CancellationToken.None))
                .Should().BeFalse("the {0} key still holds after a second run", channel);
    }

    [Theory]
    [InlineData("webchat")]
    [InlineData("voice")]
    public async Task Migration037_ShouldRefuseASecondRating_WhenWrittenOutsideTheStore(string channel)
    {
        var ds = await _fixture.CreateDatabaseAsync();
        await InsertRawAsync(ds, "t-a", "r-1", "conv-1", channel, 4, T0);

        var second = () => InsertRawAsync(ds, "t-a", "r-2", "conv-1", channel, 2, T0.AddMinutes(1));

        (await second.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23505");
    }
}
