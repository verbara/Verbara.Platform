using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Endpoints;

internal static class GdprEndpoints
{
    public static void MapGdprEndpoints(this IEndpointRouteBuilder app)
    {
        // Tenant admin endpoints
        var admin = app.MapGroup("/admin/gdpr").RequireAuthorization("AdminOnly");
        admin.MapPost("/export", ExportContactData);
        admin.MapPost("/purge", PurgeContactData);
        admin.MapPost("/purge-user", PurgeUserData);
        admin.MapGet("/purge-preview", PurgePreview);

        // Platform admin endpoints
        var mgmt = app.MapGroup("/management/gdpr").RequireAuthorization("PlatformAdminOnly");
        mgmt.MapGet("/purge-log", ListPurgeLog);

        // Retention policy endpoints (under existing management tenants path)
        var retention = app.MapGroup("/management/tenants/{tenantId}").RequireAuthorization("PlatformAdminOnly");
        retention.MapGet("/retention", GetRetentionPolicy);
        retention.MapPut("/retention", UpdateRetentionPolicy);
    }

    // --- Export ---------------------------------------------------------------

    private static async Task<IResult> ExportContactData(
        HttpContext context,
        [FromBody] GdprExportRequest body,
        [FromQuery] string? format,
        [FromServices] IGdprExportService exportService,
        [FromServices] ITenantStore tenants,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.ContactId))
            return Results.BadRequest(new ErrorResponse("contactId is required"));

        // Another tenant's contact only for the host tenant (CallerTenantScope), decided before anything is read.
        var caller = await CallerTenantScope.ResolveAsync(context, tenants, ct);
        if (caller is null)
            return CallerTenantScope.Refusal();

        var tenantId = caller.Resolved;
        var result = await exportService.ExportContactDataAsync(tenantId.Value, body.ContactId, ct);

        var normalizedFormat = string.IsNullOrWhiteSpace(format) ? "json" : format.ToLowerInvariant();

        IResult response;
        if (normalizedFormat == "csv")
        {
            var formatter = context.RequestServices.GetRequiredKeyedService<IGdprExportFormatter>("csv");
            var exportData = BuildExportData(result, body.ContactId);
            var bytes = await formatter.FormatAsync(exportData, ct);
            var fileName = $"gdpr-export-{body.ContactId}-{DateTimeOffset.UtcNow:yyyyMMdd}{formatter.FileExtension}";
            response = Results.File(bytes, formatter.ContentType, fileName);
        }
        else
        {
            response = Results.Ok(result);
        }

        var notificationService = context.RequestServices.GetService<Verbara.Platform.Api.Services.NotificationService>();
        if (notificationService is not null)
        {
            _ = notificationService.CreateAsync(
                tenantId.Value, "gdpr.export_completed",
                "Data Export Ready",
                $"Data export for contact {body.ContactId} is ready for download.",
                "/admin/gdpr",
                CancellationToken.None);
        }

        return response;
    }

    // --- Purge (contact) ------------------------------------------------------

    private static async Task<Results<Ok<PurgeResult>, BadRequest<ErrorResponse>, JsonHttpResult<ErrorResponse>>> PurgeContactData(
        HttpContext context,
        [FromBody] GdprPurgeRequest body,
        [FromServices] IGdprPurgeService purgeService,
        [FromServices] ITenantStore tenants,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.ContactId))
            return TypedResults.BadRequest(new ErrorResponse("contactId is required"));
        if (string.IsNullOrWhiteSpace(body.Reason))
            return TypedResults.BadRequest(new ErrorResponse("reason is required"));

        // Another tenant's data only for the host tenant (CallerTenantScope), decided before anything is deleted.
        var caller = await CallerTenantScope.ResolveAsync(context, tenants, ct);
        if (caller is null)
            return CallerTenantScope.Refusal();

        var tenantId = caller.Resolved;
        var userId = context.User.FindFirst("sub")?.Value ?? "unknown";

        var result = await purgeService.PurgeContactDataAsync(
            tenantId.Value, body.ContactId, userId, body.Reason, ct);

        var notificationService = context.RequestServices.GetService<Verbara.Platform.Api.Services.NotificationService>();
        if (notificationService is not null)
        {
            _ = notificationService.CreateAsync(
                tenantId.Value, "gdpr.purge_completed",
                "Data Purge Completed",
                $"Data purge for contact {body.ContactId} has been completed.",
                "/admin/gdpr",
                CancellationToken.None);
        }

        return TypedResults.Ok(result);
    }

    // --- Purge (user) ---------------------------------------------------------

    private static async Task<Results<Ok<PurgeResult>, BadRequest<ErrorResponse>, JsonHttpResult<ErrorResponse>>> PurgeUserData(
        HttpContext context,
        [FromBody] GdprUserPurgeRequest body,
        [FromServices] IGdprPurgeService purgeService,
        [FromServices] PlatformEventBus eventBus,
        [FromServices] IAuditService audit,
        [FromServices] ITenantStore tenants,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.UserId))
            return TypedResults.BadRequest(new ErrorResponse("userId is required"));
        if (string.IsNullOrWhiteSpace(body.Reason))
            return TypedResults.BadRequest(new ErrorResponse("reason is required"));

        var confirmHeader = context.Request.Headers["X-Confirm-Purge"].ToString();
        if (!string.Equals(confirmHeader, "true", StringComparison.OrdinalIgnoreCase))
            return TypedResults.BadRequest(new ErrorResponse("X-Confirm-Purge: true header is required to confirm destructive operation"));

        // Before the purge, the revocation event and the audit entry: a refusal changes nothing.
        var caller = await CallerTenantScope.ResolveAsync(context, tenants, ct);
        if (caller is null)
            return CallerTenantScope.Refusal();

        var tenantId = caller.Resolved;
        var performedBy = context.User.FindFirst("sub")?.Value ?? "unknown";

        var result = await purgeService.PurgeUserDataAsync(
            tenantId.Value, body.UserId, performedBy, body.Reason, ct);

        // The purge deletes the account, so it ends the account's live connections exactly as
        // DELETE /admin/users/{id} does: hub connections and SSE streams were authenticated once
        // and would otherwise stay open on every node. (The purge itself revoked its refresh tokens.)
        eventBus.Publish(new UserAccessRevokedEvent(tenantId.Value, body.UserId, UserAccessRevokedEvent.DeletedReason));

        // Audited as the account deletion it is, alongside the purge log's tombstone. No personal
        // data: the user id, the purge id and who acted.
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["via"] = "gdpr_purge",
            ["purge_id"] = result.PurgeId,
            ["ip"] = context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            ["endpoint"] = context.Request.Path.Value ?? "",
        };
        CallerIdentity.AddImpersonationContext(metadata, context.User);
        await audit.RecordAsync(
            tenantId,
            category: "auth",
            action: "user.deleted",
            severity: "warning",
            actorId: CallerIdentity.ResolveUserIdOrSystem(context.User),
            actorType: "user",
            targetId: body.UserId,
            targetType: "User",
            metadata: metadata,
            ct: ct);

        return TypedResults.Ok(result);
    }

    // --- Purge Preview --------------------------------------------------------

    private static async Task<Results<Ok<UserPurgePreview>, BadRequest<ErrorResponse>, JsonHttpResult<ErrorResponse>>> PurgePreview(
        HttpContext context,
        [FromQuery] string userId,
        [FromServices] IGdprPurgeService purgeService,
        [FromServices] ITenantStore tenants,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return TypedResults.BadRequest(new ErrorResponse("userId query parameter is required"));

        var caller = await CallerTenantScope.ResolveAsync(context, tenants, ct);
        if (caller is null)
            return CallerTenantScope.Refusal();

        var preview = await purgeService.PreviewUserPurgeAsync(caller.Resolved.Value, userId, ct);
        return TypedResults.Ok(preview);
    }

    // --- Purge Log ------------------------------------------------------------

    private static async Task<IResult> ListPurgeLog(
        [FromQuery] string? tenantId,
        DateRangeStart? from,
        DateRangeEnd? to,
        [FromServices] IPurgeLogStore store,
        CancellationToken ct)
    {
        var result = await store.ListAsync(tenantId, from.ToUtcInstant(), to.ToUtcInstant(), page: 1, pageSize: 50, ct);
        return Results.Ok(result);
    }

    // --- Retention Policy -----------------------------------------------------

    private static async Task<Ok<RetentionPolicyDto>> GetRetentionPolicy(
        string tenantId,
        [FromServices] ITenantRetentionPolicyStore store,
        CancellationToken ct)
    {
        var policy = await store.GetAsync(tenantId, ct);
        if (policy is null)
            return TypedResults.Ok(new RetentionPolicyDto(tenantId, null, null, null, null));

        return TypedResults.Ok(new RetentionPolicyDto(
            policy.TenantId,
            policy.ConversationRetentionDays,
            policy.AuthEventRetentionDays,
            policy.AuditRetentionDays,
            policy.UsageRecordRetentionDays));
    }

    private static async Task<Ok<RetentionPolicyDto>> UpdateRetentionPolicy(
        string tenantId,
        [FromBody] UpdateRetentionPolicyRequest body,
        [FromServices] ITenantRetentionPolicyStore store,
        CancellationToken ct)
    {
        var policy = new TenantRetentionPolicy
        {
            TenantId = tenantId,
            ConversationRetentionDays = body.ConversationRetentionDays,
            AuthEventRetentionDays = body.AuthEventRetentionDays,
            AuditRetentionDays = body.AuditRetentionDays,
            UsageRecordRetentionDays = body.UsageRecordRetentionDays,
        };

        await store.SaveAsync(policy, ct);
        return TypedResults.Ok(new RetentionPolicyDto(
            tenantId,
            policy.ConversationRetentionDays,
            policy.AuthEventRetentionDays,
            policy.AuditRetentionDays,
            policy.UsageRecordRetentionDays));
    }

    // --- Helpers --------------------------------------------------------------

    /// <summary>
    /// Adapts a <see cref="GdprExportResult"/> (the rich service result) into the
    /// flat <see cref="GdprExportData"/> model consumed by export formatters.
    /// </summary>
    private static GdprExportData BuildExportData(GdprExportResult result, string contactId) =>
        new()
        {
            SubjectId = result.Subject?.ContactId ?? contactId,
            SubjectType = "contact",
            ExportedAt = result.ExportedAt,
        };
}

// --- DTOs --------------------------------------------------------------------

internal sealed record GdprExportRequest(string ContactId);
internal sealed record GdprPurgeRequest(string ContactId, string Reason);
internal sealed record GdprUserPurgeRequest(string UserId, string Reason);

internal sealed record RetentionPolicyDto(
    string TenantId,
    int? ConversationRetentionDays,
    int? AuthEventRetentionDays,
    int? AuditRetentionDays,
    int? UsageRecordRetentionDays);

internal sealed record UpdateRetentionPolicyRequest(
    int? ConversationRetentionDays,
    int? AuthEventRetentionDays,
    int? AuditRetentionDays,
    int? UsageRecordRetentionDays);
