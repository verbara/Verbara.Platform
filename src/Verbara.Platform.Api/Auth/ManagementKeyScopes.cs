using System.Security.Claims;

namespace Verbara.Platform.Api.Auth;

/// <summary>
/// Whether a management API key's scopes grant a permission: the one matching rule
/// <see cref="PlatformAdminAuthorizationHandler"/> and <see cref="TenantPermissionAuthorizationHandler"/> share, so
/// the two gates cannot drift (ADR-0019).
/// </summary>
internal static class ManagementKeyScopes
{
    /// <summary>
    /// ADMIN-002 (PREPUB-2026-05-09): mirror <c>ApiKey.HasScope</c> wildcard
    /// expansion against the principal's <c>scope</c> claims. Three branches:
    /// <list type="bullet">
    /// <item>Exact match: <c>scope = required</c>.</item>
    /// <item>Legacy blanket back-compat: <c>scope == "platform:*"</c> grants
    /// any platform-admin permission. Documented in ADR-0019 as deprecated for
    /// v1.13.x; remove the wildcard interpretation in v1.15.x per the migration
    /// path captured there.</item>
    /// <item>Prefix wildcard: <c>scope</c> ends in <c>":*"</c> and the prefix
    /// matches the start of <paramref name="requiredPermission"/> (mirrors
    /// <c>ApiKey.HasScope</c>).</item>
    /// </list>
    /// </summary>
    internal static bool Grants(ClaimsPrincipal principal, string requiredPermission)
    {
        ArgumentNullException.ThrowIfNull(principal);
        foreach (var claim in principal.FindAll("scope"))
        {
            var scope = claim.Value;
            if (string.Equals(scope, requiredPermission, StringComparison.Ordinal))
                return true;

            // Legacy "platform:*" blanket — kept through v1.13.x for back-compat.
            if (string.Equals(scope, "platform:*", StringComparison.Ordinal))
                return true;

            // Generic prefix wildcard ("admin:*" matches "admin:foo").
            if (scope.EndsWith(":*", StringComparison.Ordinal))
            {
                var prefix = scope[..^1]; // "admin:*" → "admin:"
                if (requiredPermission.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="principal"/> was authenticated by a management API key.</summary>
    internal static bool IsManagementKey(ClaimsPrincipal principal) =>
        string.Equals(principal.FindFirst("key_type")?.Value, "management", StringComparison.Ordinal);
}
