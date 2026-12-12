using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// An <see cref="ITenantLifecycleHandler"/> that records every callback by tenant id, so a test can assert that a
/// refused request ran no lifecycle handler and that an allowed one ran exactly one (deleted-tenant-stays-deleted,
/// tasks 2.2 and 2.4).
/// </summary>
internal sealed class TenantLifecycleRecorder : ITenantLifecycleHandler
{
    public List<string> Created { get; } = [];

    public List<string> Suspended { get; } = [];

    public List<string> Deleted { get; } = [];

    /// <summary>Every callback of any kind for <paramref name="tenantId"/>.</summary>
    public int CallbacksFor(string tenantId)
    {
        lock (Created)
            return Created.Count(t => t == tenantId) + Suspended.Count(t => t == tenantId) + Deleted.Count(t => t == tenantId);
    }

    public ValueTask OnTenantCreatedAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        lock (Created) Created.Add(tenant.TenantId);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnTenantSuspendedAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        lock (Created) Suspended.Add(tenantId);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnTenantDeletedAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        lock (Created) Deleted.Add(tenantId);
        return ValueTask.CompletedTask;
    }
}
