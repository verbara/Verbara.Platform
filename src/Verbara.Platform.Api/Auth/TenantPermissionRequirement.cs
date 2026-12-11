using Microsoft.AspNetCore.Authorization;

namespace Verbara.Platform.Api.Auth;

/// <summary>
/// A permission gate that callers of any tenant type may pass (Platform, Partner or Customer), unlike
/// <see cref="PlatformAdminRequirement"/>, which is a host-tenant gate. Handled by
/// <see cref="TenantPermissionAuthorizationHandler"/>.
/// </summary>
/// <remarks>
/// The gate decides only whether the caller holds <see cref="Permission"/>; it says nothing about which tenant the
/// request reads. A surface behind it scopes its read to the caller's own tenant and decides any cross-tenant read
/// itself (the audit viewer: <c>AuditAdminEndpoints</c>, host tenant only).
/// </remarks>
internal sealed class TenantPermissionRequirement : IAuthorizationRequirement
{
    public string Permission { get; }

    public TenantPermissionRequirement(string permission)
    {
        ArgumentException.ThrowIfNullOrEmpty(permission);
        Permission = permission;
    }
}
