using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Core;

/// <summary>
/// Which tenants are served: their requests are answered and the background services process them. The refused
/// statuses are the ones written down, so a status not listed here is served.
/// </summary>
public static class TenantServing
{
    /// <summary>The statuses at which a tenant is not served.</summary>
    public static IReadOnlyList<TenantStatus> RefusedStatuses { get; } =
        [TenantStatus.Suspended, TenantStatus.PendingDeletion, TenantStatus.Deleted];

    /// <summary>Whether a tenant at <paramref name="status"/> is served.</summary>
    public static bool IsServed(TenantStatus status) => !RefusedStatuses.Contains(status);
}
