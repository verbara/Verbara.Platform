using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Verbara.Platform.Api.Endpoints.Shared;

namespace Verbara.Platform.Api.Endpoints.Audit;

/// <summary>
/// R5.2 PB.1 — admin audit log viewer endpoints.
/// </summary>
/// <remarks>
/// Two surfaces gated behind the <c>system:audit:view</c> / <c>system:audit:export</c>
/// permissions (ADR-0037; previously the uncatalogued <c>audit.read</c> /
/// <c>audit.export</c>, which no principal could hold):
/// <list type="bullet">
///   <item><description><c>GET /admin/audit/events</c> — paginated query with rich filters.</description></item>
///   <item><description><c>GET /admin/audit/export</c> — streaming CSV / JSON export of the same filter shape.</description></item>
/// </list>
/// A caller of any tenant type (Platform, Partner or Customer) that holds the
/// permission passes the gate (<c>TenantPermissionRequirement</c>, the
/// <c>AuditAdminGate</c> / <c>AuditAdminExportGate</c> policies wired in
/// <c>Program.cs</c>), and both endpoints read the tenant of the caller's
/// credential, never the tenant header. Another tenant's audit, named by the
/// <c>tenantId</c> parameter, is read only by an <c>Admin</c>-role caller of the
/// host tenant; that decision is made here, in <see cref="ResolveTenantScopeAsync"/>,
/// not by the gate.
///
/// The legacy <c>/admin/audit</c> endpoints in <see cref="AuditEndpoints"/>
/// (root namespace) remain wired with the <c>AdminOnly</c> policy for
/// back-compat with the original audit page.
/// </remarks>
internal static partial class AuditAdminEndpoints
{
    public const string QueryPolicy = "AuditAdminGate";
    public const string ExportPolicy = "AuditAdminExportGate";

    private const int DefaultRetentionDays = 90;
    public const string RetentionHeader = "X-Audit-Retention-Days";

    public static void MapAuditAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/audit");

        group.MapGet("/events", QueryEvents).RequireAuthorization(QueryPolicy);
        group.MapGet("/export", ExportEvents).RequireAuthorization(ExportPolicy);
    }

    // ─── Query (paginated) ───────────────────────────────────────────────────

    private static async Task<Results<Ok<PagedResult<AuditEventDto>>, ForbidHttpResult>> QueryEvents(
        HttpContext context,
        [FromServices] IAuditQueryService service,
        [FromServices] IFeatureGateService featureGate,
        [FromServices] ITenantStore tenants,
        string? actionPrefix = null,
        string? actor = null,
        string? target = null,
        DateRangeStart? from = null,
        DateRangeEnd? to = null,
        string? tenantId = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        var (effectiveTenant, error) = await ResolveTenantScopeAsync(context, tenants, tenantId, ct);
        if (error is not null)
            return error;

        var filter = new AuditQueryFilter
        {
            ActionPrefix = NullIfEmpty(actionPrefix),
            Actor = NullIfEmpty(actor),
            Target = NullIfEmpty(target),
            From = from.ToUtcInstant(),
            To = to.ToUtcInstant(),
            TenantId = effectiveTenant.Value,
            Page = page > 0 ? page : 1,
            PageSize = ClampPageSize(pageSize),
        };

        var result = await service.QueryAsync(effectiveTenant, filter, ct);

        var retention = ResolveRetentionDays(featureGate, effectiveTenant.Value);
        context.Response.Headers[RetentionHeader] =
            retention.ToString(CultureInfo.InvariantCulture);

        return TypedResults.Ok(result);
    }

    // ─── Export (streaming) ──────────────────────────────────────────────────

    // An export never looks like a complete file when it is not one. The first row is read (and, for JSON,
    // serialized) before any header is set, so a failure there is an ordinary error response with no
    // attachment; a failure after rows were sent cannot change the status any more, so it is logged once and
    // the connection is aborted, leaving the JSON array open. An export with no matching row is still a 200.
    private static async Task ExportEvents(
        HttpContext context,
        [FromServices] IAuditQueryService service,
        [FromServices] IFeatureGateService featureGate,
        [FromServices] ITenantStore tenants,
        [FromServices] ILoggerFactory loggerFactory,
        string? format = "csv",
        string? actionPrefix = null,
        string? actor = null,
        string? target = null,
        DateRangeStart? from = null,
        DateRangeEnd? to = null,
        string? tenantId = null,
        CancellationToken ct = default)
    {
        var (effectiveTenant, error) = await ResolveTenantScopeAsync(context, tenants, tenantId, ct);
        if (error is not null)
        {
            await error.ExecuteAsync(context);
            return;
        }

        var filter = new AuditQueryFilter
        {
            ActionPrefix = NullIfEmpty(actionPrefix),
            Actor = NullIfEmpty(actor),
            Target = NullIfEmpty(target),
            From = from.ToUtcInstant(),
            To = to.ToUtcInstant(),
            TenantId = effectiveTenant.Value,
        };

        var retention = ResolveRetentionDays(featureGate, effectiveTenant.Value);
        var fmt = (format ?? "csv").ToLowerInvariant();
        var progress = new ExportProgress();
        try
        {
            if (fmt == "json")
                await StreamJsonAsync(context, service, effectiveTenant, filter, retention, progress, ct);
            else
                await StreamCsvAsync(context, service, effectiveTenant, filter, retention, progress, ct);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The caller went away: nothing to report and nobody to report it to.
        }
        catch (Exception ex)
        {
            // Checked here, not in a filter: the writers' disposal, which runs before this block, flushes what they
            // buffered and so may be what started the response.
            if (!context.Response.HasStarted)
                throw;

            LogExportFailed(
                loggerFactory.CreateLogger(typeof(AuditAdminEndpoints).FullName!),
                effectiveTenant.Value,
                fmt == "json" ? "json" : "csv",
                progress.Rows,
                Activity.Current?.Id ?? context.TraceIdentifier,
                ex);
            context.Abort();
        }
    }

    private static async Task StreamCsvAsync(
        HttpContext context,
        IAuditQueryService service,
        TenantId tenantId,
        AuditQueryFilter filter,
        int retentionDays,
        ExportProgress progress,
        CancellationToken ct)
    {
        await using var rows = service.StreamAsync(tenantId, filter, ct).GetAsyncEnumerator(ct);
        var hasRow = await rows.MoveNextAsync();

        StartAttachment(context, "text/csv; charset=utf-8", "csv", retentionDays);

        // The CSV keeps its byte-order mark (spreadsheet tools read it as UTF-8).
        await using var writer = new StreamWriter(context.Response.Body, Encoding.UTF8, leaveOpen: true);

        await writer.WriteLineAsync(
            "entryId,occurredAt,action,category,severity,actorId,actorType,targetId,targetType,impersonatorId,correlationId,status".AsMemory(),
            ct);

        while (hasRow)
        {
            await writer.WriteLineAsync(CsvLine(rows.Current).AsMemory(), ct);
            progress.Rows++;
            hasRow = await rows.MoveNextAsync();
        }

        await writer.FlushAsync(ct);
    }

    private static async Task StreamJsonAsync(
        HttpContext context,
        IAuditQueryService service,
        TenantId tenantId,
        AuditQueryFilter filter,
        int retentionDays,
        ExportProgress progress,
        CancellationToken ct)
    {
        await using var rows = service.StreamAsync(tenantId, filter, ct).GetAsyncEnumerator(ct);
        var json = await rows.MoveNextAsync() ? SerializeExportRow(rows.Current) : null;

        StartAttachment(context, "application/json; charset=utf-8", "json", retentionDays);

        // No byte-order mark: the body starts with '[', as strict JSON parsers require.
        await using var writer = new StreamWriter(context.Response.Body, s_utf8NoBom, leaveOpen: true);
        await writer.WriteAsync("[".AsMemory(), ct);

        var first = true;
        while (json is not null)
        {
            if (!first)
                await writer.WriteAsync(",\n".AsMemory(), ct);
            first = false;

            await writer.WriteAsync(json.AsMemory(), ct);
            progress.Rows++;
            json = await rows.MoveNextAsync() ? SerializeExportRow(rows.Current) : null;
        }

        // Closed only on success: a failure above leaves the array open.
        await writer.WriteAsync("]".AsMemory(), ct);
        await writer.FlushAsync(ct);
    }

    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static void StartAttachment(HttpContext context, string contentType, string extension, int retentionDays)
    {
        context.Response.Headers[RetentionHeader] = retentionDays.ToString(CultureInfo.InvariantCulture);
        context.Response.ContentType = contentType;
        context.Response.Headers["Content-Disposition"] =
            $"attachment; filename=\"audit-export-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.{extension}\"";
    }

    private static string CsvLine(AuditEventDto dto) => string.Join(',', new[]
    {
        CsvEscape(dto.EntryId),
        CsvEscape(dto.OccurredAt.ToString("O", CultureInfo.InvariantCulture)),
        CsvEscape(dto.Action),
        CsvEscape(dto.Category),
        CsvEscape(dto.Severity),
        CsvEscape(dto.ActorId),
        CsvEscape(dto.ActorType),
        CsvEscape(dto.TargetId ?? string.Empty),
        CsvEscape(dto.TargetType ?? string.Empty),
        CsvEscape(dto.ImpersonatorId ?? string.Empty),
        CsvEscape(dto.CorrelationId ?? string.Empty),
        CsvEscape(dto.Status),
    });

    /// <summary>
    /// One JSON export row. A snapshot is written as it is when it is <see langword="null"/>, a
    /// <see cref="JsonElement"/> (what the Postgres store returns) or a string, and as its text otherwise (what the
    /// Postgres store persists for a type without serializer metadata), so no snapshot type can fail the export.
    /// </summary>
    private static string SerializeExportRow(AuditEventDto dto) =>
        JsonSerializer.Serialize(
            dto with { Before = ExportSnapshot(dto.Before), After = ExportSnapshot(dto.After) },
            AuditJsonContext.Default.AuditEventDto);

    private static object? ExportSnapshot(object? snapshot) => snapshot switch
    {
        null => null,
        JsonElement or string => snapshot,
        _ => snapshot.ToString(),
    };

    [LoggerMessage(EventId = 1, Level = LogLevel.Error,
        Message = "Audit export failed after the response started; connection aborted (tenant {TenantId}, format {Format}, rows written {RowsWritten}, trace {TraceId}).")]
    private static partial void LogExportFailed(
        ILogger logger, string tenantId, string format, int rowsWritten, string traceId, Exception exception);

    private sealed class ExportProgress
    {
        public int Rows { get; set; }
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static async Task<(TenantId Tenant, ForbidHttpResult? Error)> ResolveTenantScopeAsync(
        HttpContext context, ITenantStore tenants, string? requestedTenant, CancellationToken ct)
    {
        // The credential's tenant, never the header: no tenant claim, a non-host impersonator, or a
        // non-host caller whose header names another tenant is refused (CallerTenantScope). A tenantId
        // naming another tenant is honoured only for an Admin-role caller of the host tenant; anyone
        // else is refused rather than silently scoped back to its own tenant.
        var caller = await CallerTenantScope.ResolveAsync(context, tenants, ct);
        if (caller is null)
            return (default, TypedResults.Forbid());

        if (string.IsNullOrEmpty(requestedTenant)
            || string.Equals(requestedTenant, caller.Credential.Value, StringComparison.Ordinal))
        {
            return (caller.Credential, null);
        }

        var roleClaim = context.User.FindFirst(ClaimTypes.Role)?.Value
            ?? context.User.FindFirst("role")?.Value;
        if (caller.IsHost && roleClaim is ("Admin" or "SystemAdmin" or "PlatformAdmin"))
            return (new TenantId(requestedTenant), null);

        return (default, TypedResults.Forbid());
    }

    private static int ResolveRetentionDays(IFeatureGateService featureGate, string tenantId)
    {
        try
        {
            var days = featureGate.GetAuditRetentionDays(tenantId);
            return days > 0 ? days : DefaultRetentionDays;
        }
        catch
        {
            return DefaultRetentionDays;
        }
    }

    private static int ClampPageSize(int requested)
    {
        if (requested <= 0) return 50;
        if (requested > 500) return 500;
        return requested;
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static string CsvEscape(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        var needsQuotes = value.Contains(',', StringComparison.Ordinal)
            || value.Contains('"', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal)
            || value.Contains('\r', StringComparison.Ordinal);
        if (!needsQuotes)
            return value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(AuditEventDto))]
[JsonSerializable(typeof(PagedResult<AuditEventDto>))]
[JsonSerializable(typeof(JsonElement))]
internal partial class AuditJsonContext : JsonSerializerContext;
