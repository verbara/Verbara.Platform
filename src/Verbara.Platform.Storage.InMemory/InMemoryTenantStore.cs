using System.Collections.Concurrent;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.InMemory;

public sealed class InMemoryTenantStore : ITenantStore
{
    // Ordinal, as the database keys tenant ids (tenants.tenant_id TEXT PRIMARY KEY): ACME and acme are two tenants.
    private readonly ConcurrentDictionary<string, Tenant> _tenants = new(StringComparer.Ordinal);

    public ValueTask<Tenant?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        _tenants.TryGetValue(tenantId, out var tenant);
        return new(tenant);
    }

    /// <summary>
    /// The tenants that are served (<see cref="TenantServing"/>): "active" here means served, so a tenant with a
    /// payment warning is listed.
    /// </summary>
    public ValueTask<IReadOnlyList<Tenant>> GetAllActiveAsync(CancellationToken cancellationToken = default)
    {
        var result = _tenants.Values
            .Where(t => TenantServing.IsServed(t.Status))
            .ToList();
        return new(result);
    }

    public ValueTask UpsertAsync(Tenant tenant, CancellationToken cancellationToken = default)
    {
        // Enforce: only one Platform tenant allowed
        if (tenant.Type == TenantType.Platform)
        {
            var existing = _tenants.Values.FirstOrDefault(t => t.Type == TenantType.Platform);
            if (existing is not null && existing.TenantId != tenant.TenantId)
                throw new InvalidOperationException("Only one Platform tenant is allowed.");
        }

        // Enforce: max depth 3 (Platform -> Partner -> Customer)
        if (tenant.ParentTenantId is not null)
        {
            if (_tenants.TryGetValue(tenant.ParentTenantId, out var parent))
            {
                if (parent.ParentTenantId is not null &&
                    _tenants.TryGetValue(parent.ParentTenantId, out var grandparent) &&
                    grandparent.ParentTenantId is not null)
                {
                    throw new InvalidOperationException("Maximum tenant hierarchy depth (3 levels) exceeded.");
                }
            }
        }

        // deleted-tenant-stays-deleted (design D3): a stored Deleted tenant stays Deleted; every other field is written.
        // A copy, so the caller's instance is not changed.
        if (tenant.Status != TenantStatus.Deleted
            && _tenants.TryGetValue(tenant.TenantId, out var stored)
            && stored.Status == TenantStatus.Deleted)
        {
            var kept = new Tenant
            {
                TenantId = tenant.TenantId,
                Name = tenant.Name,
                Status = TenantStatus.Deleted,
                Type = tenant.Type,
                ParentTenantId = tenant.ParentTenantId,
                Options = tenant.Options,
                Metadata = tenant.Metadata,
                CreatedAt = tenant.CreatedAt,
                UpdatedAt = tenant.UpdatedAt,
            };
            _tenants[tenant.TenantId] = kept;
            return default;
        }

        _tenants[tenant.TenantId] = tenant;
        return default;
    }

    public ValueTask UpdateStatusAsync(string tenantId, TenantStatus status, CancellationToken cancellationToken = default)
    {
        // deleted-tenant-stays-deleted (design D3): a Deleted tenant is terminal; the write skips it.
        if (_tenants.TryGetValue(tenantId, out var existing) && existing.Status != TenantStatus.Deleted)
        {
            // A child that is not Deleted blocks the delete: it can come back, and a delete cannot be undone
            if (status == TenantStatus.Deleted)
            {
                var hasChildren = _tenants.Values
                    .Any(t => t.ParentTenantId == tenantId && t.Status != TenantStatus.Deleted);
                if (hasChildren)
                    throw new TenantHasChildrenException(tenantId);
            }

            existing.Status = status;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }

        return default;
    }

    /// <summary>Every stored tenant, of any status.</summary>
    internal IReadOnlyList<Tenant> Snapshot() => [.. _tenants.Values];

    public ValueTask<Tenant?> GetHostTenantAsync(CancellationToken cancellationToken = default)
    {
        var host = _tenants.Values.FirstOrDefault(t => t.Type == TenantType.Platform);
        return new(host);
    }

    public ValueTask<IReadOnlyList<Tenant>> GetChildrenAsync(string parentTenantId, CancellationToken cancellationToken = default)
    {
        var children = _tenants.Values
            .Where(t => t.ParentTenantId == parentTenantId)
            .ToList();
        return new(children);
    }
}
