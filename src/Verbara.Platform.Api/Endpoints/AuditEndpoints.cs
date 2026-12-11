using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Microsoft.AspNetCore.Mvc;
using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Endpoints;

/// <summary>
/// The legacy audit routes: <c>GET /admin/audit</c> and <c>GET /admin/audit/{entityType}/{entityId}</c>, behind
/// the <c>AdminOnly</c> role gate.
/// </summary>
/// <remarks>
/// They read the request's resolved tenant as <see cref="CallerTenantScope"/> admits it: the caller's own tenant,
/// or for a caller of the host tenant the tenant its header names. Any other caller whose request names another
/// tenant — a Partner naming its child, a Partner's impersonation of its child — is refused with 403.
/// </remarks>
internal static class AuditEndpoints
{
    public static void MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/audit").RequireAuthorization("AdminOnly");

        group.MapGet("/", SearchAuditLog);
        group.MapGet("/{entityType}/{entityId}", GetEntityHistory);
    }

    // ─── Handlers ─────────────────────────────────────────────────────────────

    private static async Task<IResult> SearchAuditLog(
        HttpContext context,
        [FromServices] IAuditStore store,
        [FromServices] ITenantStore tenants,
        string? action = null,
        string? entityType = null,
        string? performedBy = null,
        DateRangeStart? from = null,
        DateRangeEnd? to = null,
        string? category = null,
        string? severity = null,
        string? actorId = null,
        string? targetId = null,
        string? targetType = null,
        Guid? correlationId = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        var caller = await CallerTenantScope.ResolveAsync(context, tenants, ct);
        if (caller is null)
            return CallerTenantScope.Refusal();

        var query = new AuditQuery(
            Action: action,
            EntityType: entityType,
            PerformedBy: performedBy,
            From: from.ToUtcInstant(),
            To: to.ToUtcInstant(),
            Page: page,
            PageSize: pageSize,
            Category: category,
            Severity: severity,
            ActorId: actorId,
            TargetId: targetId,
            TargetType: targetType,
            CorrelationId: correlationId);

        var result = await store.SearchAsync(caller.Resolved, query, ct);
        return Results.Ok(result);
    }

    private static async Task<IResult> GetEntityHistory(
        string entityType,
        string entityId,
        HttpContext context,
        [FromServices] IAuditStore store,
        [FromServices] ITenantStore tenants,
        CancellationToken ct)
    {
        var caller = await CallerTenantScope.ResolveAsync(context, tenants, ct);
        if (caller is null)
            return CallerTenantScope.Refusal();

        var entries = await store.GetByEntityAsync(caller.Resolved, entityType, entityId, ct);
        return Results.Ok(entries);
    }
}
