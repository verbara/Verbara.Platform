using Verbara.Platform.Api.Auth;
using Verbara.Platform.Api.Serialization;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Verbara.Platform.Api.Endpoints.Shared;

/// <summary>
/// The tenant a caller's credential names, the tenant its request resolved (tenant header or subdomain), and whether
/// the credential's tenant is the host (Platform-type) tenant: what a route needs to decide which tenant it reads.
/// </summary>
/// <param name="Credential">The tenant of the caller's token or key (<c>tenant_id</c>, else <c>tid</c>).</param>
/// <param name="Resolved">
/// The request's resolved tenant. Equal to <paramref name="Credential"/> (ordinal) unless the caller is of the host
/// tenant: <see cref="CallerTenantScope.ResolveAsync"/> refuses any other caller whose request names another tenant.
/// </param>
/// <param name="IsHost">Whether <paramref name="Credential"/> is a tenant of type Platform.</param>
internal sealed record CallerTenant(TenantId Credential, TenantId Resolved, bool IsHost);

/// <summary>
/// One rule for every route on which only the host tenant may act on another tenant: the audit viewer's cross-tenant
/// read, the legacy audit routes, the GDPR contact export and purge routes, and the sign-in events.
/// </summary>
/// <remarks>
/// <para><see cref="ResolveAsync"/> refuses (returns <see langword="null"/>):</para>
/// <list type="number">
///   <item><description>a credential that names no tenant;</description></item>
///   <item><description>an impersonation token whose impersonator's tenant is not the host tenant — a Partner
///   administrator impersonating its own child acts as nobody's administrator here;</description></item>
///   <item><description>a caller not of the host tenant whose request resolves another tenant than its credential's
///   (ordinal), such as a Partner administrator naming its child in <c>X-Tenant-Id</c>. The request named that tenant,
///   so answering with the caller's own data would answer a different tenant than the one asked for.</description></item>
/// </list>
/// <para>
/// Otherwise it admits: the resolved tenant equals the credential's, or the caller is of the host tenant, which keeps
/// reaching another tenant through the tenant header. Each route then picks <see cref="CallerTenant.Resolved"/> (the
/// legacy audit and GDPR routes, which take no tenant parameter) or <see cref="CallerTenant.Credential"/> (the audit
/// viewer and the sign-in events, which never follow the header).
/// </para>
/// </remarks>
internal static class CallerTenantScope
{
    /// <summary>The <c>error</c> of the 403 <see cref="Refusal"/> returns.</summary>
    internal const string RefusedMessage = "This credential may not act on the requested tenant.";

    /// <summary>Applies the rules above to the request's caller; <see langword="null"/> means refuse with 403.</summary>
    internal static async Task<CallerTenant?> ResolveAsync(HttpContext context, ITenantStore tenants, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenants);

        var user = context.User;
        var credential = user.FindFirst("tenant_id")?.Value ?? user.FindFirst("tid")?.Value;
        if (string.IsNullOrEmpty(credential))
            return null;

        var impersonatorTenant = user.FindFirst("impersonator_tenant")?.Value;
        if ((AccountStatusGate.IsImpersonation(user) || impersonatorTenant is not null)
            && !await IsHostTenantAsync(tenants, impersonatorTenant, ct))
        {
            return null;
        }

        var resolved = context.Items.TryGetValue("TenantId", out var item) && item is TenantId resolvedTenant
            ? resolvedTenant.Value
            : credential;

        var isHost = await IsHostTenantAsync(tenants, credential, ct);
        if (!isHost && !string.Equals(resolved, credential, StringComparison.Ordinal))
            return null;

        return new CallerTenant(new TenantId(credential), new TenantId(resolved), isHost);
    }

    /// <summary>The 403 a route answers when <see cref="ResolveAsync"/> refuses.</summary>
    internal static JsonHttpResult<ErrorResponse> Refusal() =>
        TypedResults.Json(new ErrorResponse(RefusedMessage), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

    private static async Task<bool> IsHostTenantAsync(ITenantStore tenants, string? tenantId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(tenantId))
            return false;

        var tenant = await tenants.GetAsync(tenantId, ct);
        return tenant?.Type == TenantType.Platform;
    }
}
