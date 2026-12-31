using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// The six tenant statuses, each with whether a tenant at it is served: its requests are answered, and the background
/// services process it (tenants-with-a-payment-warning-are-served, spec <c>tenant-lifecycle</c>).
/// </summary>
public static class TenantStatusCases
{
    public static TheoryData<TenantStatus, bool> All => new()
    {
        { TenantStatus.Active, true },
        { TenantStatus.Warning, true },
        { TenantStatus.Degraded, true },
        { TenantStatus.Suspended, false },
        { TenantStatus.PendingDeletion, false },
        { TenantStatus.Deleted, false },
    };
}
