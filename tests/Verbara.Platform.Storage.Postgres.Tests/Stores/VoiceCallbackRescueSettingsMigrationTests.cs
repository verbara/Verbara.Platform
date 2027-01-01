using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Identity;
using Verbara.Platform.Storage.Postgres.Stores;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.3 (design D5): migration 040 adds
/// <c>tenant_auth_config.voice_callback_max_retries</c> (<c>SMALLINT NOT NULL DEFAULT 2</c>, check 0..2), and both
/// voice-rescue columns (the retries and <c>voice_callback_grace_seconds</c>) are set by SQL only: the store reads them
/// in <c>GetAsync</c> and neither branch of <c>SaveAsync</c>'s upsert names them. Live-DB (Testcontainers): runs in
/// CI's "Live-DB Tests (Postgres)" job.
/// </summary>
[Trait("Category", "Integration")]
public sealed class VoiceCallbackRescueSettingsMigrationTests : IClassFixture<ConversationClockFixture>
{
    private const string Migration040 = "040_VoiceCallbackMaxRetries.sql";

    private readonly ConversationClockFixture _fixture;

    public VoiceCallbackRescueSettingsMigrationTests(ConversationClockFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Migration040_ShouldReadTwoRetries_WhenTheRowWasWrittenBeforeTheColumn()
    {
        var ds = await _fixture.CreateDatabaseBeforeAsync(Migration040);
        await ConversationClockFixture.ExecuteAsync(ds, "INSERT INTO tenant_auth_config (tenant_id) VALUES ('t-old')");

        await ConversationClockFixture.ApplyMigrationsFromAsync(ds, Migration040);

        (await RetriesAsync(ds, "t-old")).Should().Be(2);
        var config = await new PostgresTenantAuthConfigStore(ds, _fixture.DataProtection).GetAsync("t-old", CancellationToken.None);
        config!.VoiceCallbackMaxRetries.Should().Be(2);
        config.VoiceCallbackGraceSeconds.Should().Be(25);
    }

    [Fact]
    public async Task Migration040_ShouldChangeNothing_WhenReapplied()
    {
        var ds = await _fixture.CreateDatabaseAsync();
        await ConversationClockFixture.ExecuteAsync(ds, "INSERT INTO tenant_auth_config (tenant_id) VALUES ('t-re')");
        await SetAsync(ds, "t-re", retries: 1, grace: null);

        await ConversationClockFixture.ApplyMigrationAsync(ds, Migration040);

        (await RetriesAsync(ds, "t-re")).Should().Be(1);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    public async Task Migration040_ShouldRefuseTheValue_WhenSqlSetsRetriesOutsideZeroToTwo(int retries)
    {
        var ds = await _fixture.CreateDatabaseAsync();
        await ConversationClockFixture.ExecuteAsync(ds, "INSERT INTO tenant_auth_config (tenant_id) VALUES ('t-check')");

        var act = () => SetAsync(ds, "t-check", retries, grace: null);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        (await RetriesAsync(ds, "t-check")).Should().Be(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Migration040_ShouldAcceptTheValue_WhenSqlSetsRetriesInsideZeroToTwo(int retries)
    {
        var ds = await _fixture.CreateDatabaseAsync();
        await ConversationClockFixture.ExecuteAsync(ds, "INSERT INTO tenant_auth_config (tenant_id) VALUES ('t-ok')");

        await SetAsync(ds, "t-ok", retries, grace: null);

        (await RetriesAsync(ds, "t-ok")).Should().Be(retries);
    }

    [Fact]
    public async Task SaveAsync_ShouldWriteTheColumnDefaults_WhenANewRowCarriesOtherRescueValues()
    {
        var ds = await _fixture.CreateDatabaseAsync();
        var store = new PostgresTenantAuthConfigStore(ds, _fixture.DataProtection);

        await store.SaveAsync(
            new TenantAuthConfig { TenantId = "t-new", VoiceCallbackMaxRetries = 0, VoiceCallbackGraceSeconds = 40 },
            CancellationToken.None);

        (await RetriesAsync(ds, "t-new")).Should().Be(2, "a new row gets the column default (D5)");
        (await GraceAsync(ds, "t-new")).Should().Be(25, "a new row gets the column default (D5)");
    }

    [Fact]
    public async Task SaveAsync_ShouldKeepTheSqlSetRescueValues_WhenTheEntityCarriesOthers()
    {
        var ds = await _fixture.CreateDatabaseAsync();
        var store = new PostgresTenantAuthConfigStore(ds, _fixture.DataProtection);
        await store.SaveAsync(new TenantAuthConfig { TenantId = "t-sql" }, CancellationToken.None);
        await SetAsync(ds, "t-sql", retries: 0, grace: 0);

        var loaded = await store.GetAsync("t-sql", CancellationToken.None);
        loaded!.VoiceCallbackMaxRetries.Should().Be(0);
        loaded.VoiceCallbackGraceSeconds.Should().Be(0);
        loaded.VoiceCallbackMaxRetries = 2;
        loaded.VoiceCallbackGraceSeconds = 25;
        loaded.LockoutThreshold = 7;
        await store.SaveAsync(loaded, CancellationToken.None);

        (await RetriesAsync(ds, "t-sql")).Should().Be(0, "the whole-row save never writes the retries (D5)");
        (await GraceAsync(ds, "t-sql")).Should().Be(0, "the whole-row save never writes the grace (D5)");
        (await store.GetAsync("t-sql", CancellationToken.None))!.LockoutThreshold.Should().Be(7);
    }

    private static Task SetAsync(NpgsqlDataSource ds, string tenantId, int? retries, int? grace) =>
        ConversationClockFixture.ExecuteAsync(ds,
            "UPDATE tenant_auth_config SET " +
            "voice_callback_max_retries = COALESCE(@Retries, voice_callback_max_retries), " +
            "voice_callback_grace_seconds = COALESCE(@Grace, voice_callback_grace_seconds) " +
            "WHERE tenant_id = @TenantId",
            new NpgsqlParameter("Retries", NpgsqlDbType.Smallint) { Value = retries is null ? DBNull.Value : (object)(short)retries.Value },
            new NpgsqlParameter("Grace", NpgsqlDbType.Integer) { Value = (object?)grace ?? DBNull.Value },
            new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = tenantId });

    private static async Task<int> RetriesAsync(NpgsqlDataSource ds, string tenantId) =>
        (short)(await ConversationClockFixture.ScalarAsync(ds,
            "SELECT voice_callback_max_retries FROM tenant_auth_config WHERE tenant_id = @TenantId",
            new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = tenantId }))!;

    private static async Task<int> GraceAsync(NpgsqlDataSource ds, string tenantId) =>
        (int)(await ConversationClockFixture.ScalarAsync(ds,
            "SELECT voice_callback_grace_seconds FROM tenant_auth_config WHERE tenant_id = @TenantId",
            new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = tenantId }))!;
}
