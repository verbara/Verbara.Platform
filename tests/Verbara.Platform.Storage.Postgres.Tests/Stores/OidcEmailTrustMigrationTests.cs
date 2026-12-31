using Verbara.Platform.Identity;
using Verbara.Platform.Storage.Postgres.Stores;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// Migration 041 adds <c>tenant_auth_config.oidc_trust_email_without_verified_claim</c>
/// (<c>BOOLEAN NOT NULL DEFAULT false</c>), which the store reads and writes (Platform/ADR-0056). Live-DB
/// (Testcontainers): runs in CI's "Live-DB Tests (Postgres)" job.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OidcEmailTrustMigrationTests : IClassFixture<ConversationClockFixture>
{
    private const string Migration041 = "041_OidcTrustEmailWithoutVerifiedClaim.sql";

    private readonly ConversationClockFixture _fixture;

    public OidcEmailTrustMigrationTests(ConversationClockFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Migration041_ShouldReadFalse_WhenTheRowWasWrittenBeforeTheColumn()
    {
        var ds = await _fixture.CreateDatabaseBeforeAsync(Migration041);
        await ConversationClockFixture.ExecuteAsync(ds, "INSERT INTO tenant_auth_config (tenant_id) VALUES ('t-old')");

        await ConversationClockFixture.ApplyMigrationsFromAsync(ds, Migration041);

        var config = await new PostgresTenantAuthConfigStore(ds, _fixture.DataProtection).GetAsync("t-old", CancellationToken.None);
        config!.OidcTrustEmailWithoutVerifiedClaim.Should().BeFalse();
    }

    [Fact]
    public async Task Migration041_ShouldKeepTheStoredValue_WhenAppliedAgain()
    {
        var ds = await _fixture.CreateDatabaseAsync();
        var store = new PostgresTenantAuthConfigStore(ds, _fixture.DataProtection);
        await store.SaveAsync(
            new TenantAuthConfig { TenantId = "t-re", OidcTrustEmailWithoutVerifiedClaim = true }, CancellationToken.None);

        await ConversationClockFixture.ApplyMigrationAsync(ds, Migration041);

        (await store.GetAsync("t-re", CancellationToken.None))!.OidcTrustEmailWithoutVerifiedClaim.Should().BeTrue();
    }

    [Fact]
    public async Task SaveAsync_ShouldRoundTripTheEmailTrust_WhenInsertedAndWhenUpdated()
    {
        var ds = await _fixture.CreateDatabaseAsync();
        var store = new PostgresTenantAuthConfigStore(ds, _fixture.DataProtection);

        await store.SaveAsync(
            new TenantAuthConfig { TenantId = "t-round", OidcTrustEmailWithoutVerifiedClaim = true }, CancellationToken.None);
        var inserted = await store.GetAsync("t-round", CancellationToken.None);
        inserted!.OidcTrustEmailWithoutVerifiedClaim.Should().BeTrue();

        inserted.OidcTrustEmailWithoutVerifiedClaim = false;
        await store.SaveAsync(inserted, CancellationToken.None);
        (await store.GetAsync("t-round", CancellationToken.None))!.OidcTrustEmailWithoutVerifiedClaim.Should().BeFalse();

        inserted.OidcTrustEmailWithoutVerifiedClaim = true;
        await store.SaveAsync(inserted, CancellationToken.None);
        (await store.GetAsync("t-round", CancellationToken.None))!.OidcTrustEmailWithoutVerifiedClaim.Should().BeTrue();
    }
}
