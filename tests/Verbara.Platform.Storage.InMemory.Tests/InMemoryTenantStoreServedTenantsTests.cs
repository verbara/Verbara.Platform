using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary>
/// tenants-with-a-payment-warning-are-served task 1.5 (design D2): "active" in
/// <see cref="InMemoryTenantStore.GetAllActiveAsync"/> means served.
/// </summary>
public sealed class InMemoryTenantStoreServedTenantsTests
{
    [Theory]
    [InlineData(TenantStatus.Active, true)]
    [InlineData(TenantStatus.Warning, true)]
    [InlineData(TenantStatus.Degraded, true)]
    [InlineData(TenantStatus.Suspended, false)]
    [InlineData(TenantStatus.PendingDeletion, false)]
    [InlineData(TenantStatus.Deleted, false)]
    public async Task GetAllActiveAsync_ShouldListTheTenantOnlyWhenItIsServed_WhenItIsAtAStatus(TenantStatus status, bool served)
    {
        var store = new InMemoryTenantStore();
        await store.UpsertAsync(new Tenant { TenantId = "acme", Name = "Acme", Status = status });

        var listed = await store.GetAllActiveAsync();

        listed.Select(t => (t.TenantId, t.Status)).Should().Equal(served ? [("acme", status)] : []);
    }
}
