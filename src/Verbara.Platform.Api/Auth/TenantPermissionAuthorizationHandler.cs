using System.Security.Claims;
using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;
using Microsoft.AspNetCore.Authorization;

namespace Verbara.Platform.Api.Auth;

/// <summary>
/// Admits a caller of any tenant type that holds <see cref="TenantPermissionRequirement.Permission"/>.
/// </summary>
/// <remarks>
/// <para>Three kinds of principal, each on its own rule:</para>
/// <list type="number">
///   <item><description>A management API key passes only on a scope that grants the permission
///   (<see cref="ManagementKeyScopes.Grants"/>, shared with <see cref="PlatformAdminAuthorizationHandler"/>); the
///   <c>Admin</c> role every management key carries never admits it on its own.</description></item>
///   <item><description>An impersonation token passes only when its impersonator's tenant is the host (Platform-type)
///   tenant and the permission was minted into it (<see cref="ImpersonationPermissions"/>). A Partner administrator
///   impersonating its own child is refused whatever the token carries: only the host tenant crosses tenants,
///   impersonation included.</description></item>
///   <item><description>Anyone else passes on the <c>Admin</c>/<c>SystemAdmin</c> role, or on the permission
///   resolved for its own tenant and user — the rule of <see cref="PermissionAuthorizationHandler"/>, minus its
///   fallback to a <c>permissions</c> claim on a principal with no tenant, which fails closed here.</description></item>
/// </list>
/// </remarks>
internal sealed class TenantPermissionAuthorizationHandler : AuthorizationHandler<TenantPermissionRequirement>
{
    private readonly ITenantStore _tenantStore;
    private readonly PermissionResolver _resolver;

    public TenantPermissionAuthorizationHandler(ITenantStore tenantStore, PermissionResolver resolver)
    {
        _tenantStore = tenantStore;
        _resolver = resolver;
    }

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, TenantPermissionRequirement requirement)
    {
        var user = context.User;

        if (ManagementKeyScopes.IsManagementKey(user))
        {
            if (ManagementKeyScopes.Grants(user, requirement.Permission))
                context.Succeed(requirement);
            return;
        }

        if (AccountStatusGate.IsImpersonation(user))
        {
            if (ImpersonationPermissions.Grants(user, requirement.Permission)
                && await IsHostTenantAsync(user.FindFirst("impersonator_tenant")?.Value))
            {
                context.Succeed(requirement);
            }

            return;
        }

        var role = user.FindFirst(ClaimTypes.Role)?.Value ?? user.FindFirst("role")?.Value;
        if (role is "Admin" or "SystemAdmin")
        {
            context.Succeed(requirement);
            return;
        }

        var tenantId = user.FindFirst("tenant_id")?.Value ?? user.FindFirst("tid")?.Value;
        var userId = CallerIdentity.ResolveUserId(user);
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(userId))
            return;

        var permissions = await _resolver.ResolveAsync(new TenantId(tenantId), EntityId.From(userId), CancellationToken.None);
        if (PermissionResolver.HasPermission(permissions, requirement.Permission))
            context.Succeed(requirement);
    }

    private async Task<bool> IsHostTenantAsync(string? tenantId)
    {
        if (string.IsNullOrEmpty(tenantId))
            return false;

        var tenant = await _tenantStore.GetAsync(tenantId);
        return tenant?.Type == TenantType.Platform;
    }
}
