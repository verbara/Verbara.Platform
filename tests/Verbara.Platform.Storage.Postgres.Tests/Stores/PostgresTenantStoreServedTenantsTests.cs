using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// tenants-with-a-payment-warning-are-served task 1.5 (design D2): "active" in
/// <see cref="PostgresTenantStore.GetAllActiveAsync"/> means served. On the pinned PostgreSQL 18; the class shares one
/// database, so each case asserts on its own tenant id only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresTenantStoreServedTenantsTests(PinnedPostgres18MigrationsFixture fixture)
    : IClassFixture<PinnedPostgres18MigrationsFixture>
{
    private readonly PostgresTenantStore _store = new(fixture.DataSource);

    [Theory]
    [InlineData(TenantStatus.Active, true)]
    [InlineData(TenantStatus.Warning, true)]
    [InlineData(TenantStatus.Degraded, true)]
    [InlineData(TenantStatus.Suspended, false)]
    [InlineData(TenantStatus.PendingDeletion, false)]
    [InlineData(TenantStatus.Deleted, false)]
    public async Task GetAllActiveAsync_ShouldListTheTenantOnlyWhenItIsServed_WhenItIsAtAStatus(TenantStatus status, bool served)
    {
        var id = $"served-{Guid.NewGuid():N}";
        await _store.UpsertAsync(new Tenant { TenantId = id, Name = id, Status = status });

        var listed = await _store.GetAllActiveAsync();

        listed.Where(t => t.TenantId == id).Select(t => t.Status).Should().Equal(served ? [status] : []);
    }
}
