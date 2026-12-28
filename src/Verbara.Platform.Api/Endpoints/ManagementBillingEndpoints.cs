using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Verbara.Platform.Api.Serialization;

namespace Verbara.Platform.Api.Endpoints;

internal static class ManagementBillingEndpoints
{
    public static void MapManagementBillingEndpoints(this IEndpointRouteBuilder app)
    {
        // Rate Cards
        var rc = app.MapGroup("/management/rate-cards").RequireAuthorization("PlatformAdminOnly");
        rc.MapGet("/", ListRateCards);
        rc.MapPost("/", CreateRateCard)
            .Produces<RateCardDto>(StatusCodes.Status201Created)
            .Produces<CurrencyInvalidRefusal>(StatusCodes.Status400BadRequest);
        rc.MapPut("/{id}", UpdateRateCard);
        rc.MapDelete("/{id}", DeleteRateCard);

        // Invoices
        var inv = app.MapGroup("/management/invoices").RequireAuthorization("PlatformAdminOnly");
        inv.MapGet("/", ListInvoices);
        // 409 tenant-deleted: a Deleted tenant gets no new open invoice (tenant-delete-settles-billing).
        inv.MapPost("/generate", GenerateInvoice)
            .Produces<InvoiceDto>(StatusCodes.Status201Created)
            .Produces<ErrorResponse>(StatusCodes.Status409Conflict);
        inv.MapGet("/{id}", GetInvoice);
        inv.MapPost("/{id}/issue", IssueInvoice)
            .Produces<ErrorResponse>(StatusCodes.Status409Conflict);
        inv.MapPost("/{invoiceId}/pay", PayInvoice)
            // 409 tenant-deleted: paying does not revive a Deleted tenant (deleted-tenant-stays-deleted).
            .Produces<ErrorResponse>(StatusCodes.Status409Conflict);

        // Dunning
        var dunning = app.MapGroup("/management/tenants/{id}")
            .RequireAuthorization("PlatformAdminOnly");
        dunning.MapGet("/dunning", GetDunning);
        dunning.MapPost("/dunning/pause", PauseDunning);
        dunning.MapPost("/dunning/resume", ResumeDunning);

        // Usage & Quotas (per-tenant)
        var tb = app.MapGroup("/management/tenants/{tenantId}").RequireAuthorization("PlatformAdminOnly");
        tb.MapGet("/usage", GetUsageSummary);
        tb.MapGet("/usage/details", GetUsageDetails);
        tb.MapGet("/quota", GetQuotaStatus);
        tb.MapPut("/quota", UpdateQuota);
    }

    // ─── Rate Card Handlers ──────────────────────────────────────────────────────

    private static async Task<Ok<List<RateCardDto>>> ListRateCards(
        [FromQuery] string tenantId,
        [FromServices] IRateCardStore store,
        CancellationToken ct)
    {
        var cards = await store.ListAsync(new TenantId(tenantId), ct);
        return TypedResults.Ok(cards.Select(MapRateCardToDto).ToList());
    }

    private static async Task<IResult> CreateRateCard(
        HttpContext context,
        [FromQuery] string tenantId,
        [FromBody] CreateRateCardRequest body,
        [FromServices] IRateCardStore store,
        [FromServices] IAuditService audit,
        CancellationToken ct)
    {
        // partner-channel-pilot-fixes (rate-card-settlement-currency): ISO 4217 only, stored canonical.
        if (!Iso4217.TryCanonicalize(body.Currency, out var currency))
            return Results.BadRequest(CurrencyInvalidRefusal.For(body.Currency));

        var rateCard = new RateCard
        {
            RateCardId = EntityId.New(),
            TenantId = new TenantId(tenantId),
            Name = body.Name,
            Currency = currency,
            EffectiveFrom = body.EffectiveFrom.ToUtcInstant(),
            EffectiveTo = body.EffectiveTo.ToUtcInstant(),
            IsDefault = body.IsDefault,
            Rates = body.Rates.Select(MapDtoToRateEntry).ToList(),
        };

        await store.SaveAsync(rateCard, ct);

        // BILL-001: emit audit on create.
        await audit.RecordAsync(
            new TenantId(tenantId),
            category: "billing",
            action: BillingAuditEventTypes.RateCardCreated,
            severity: "warning",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: rateCard.RateCardId.Value,
            targetType: "rate_card",
            changes: AuditChanges.Of(
                before: null,
                after: new RateCardAudit(Name: rateCard.Name, Currency: rateCard.Currency, IsDefault: rateCard.IsDefault, RateCount: rateCard.Rates.Count), ApiJsonContext.Default.RateCardAudit),
            metadata: BuildMetadata(context, tenantId),
            ct: ct);

        return Results.Created($"/management/rate-cards/{rateCard.RateCardId.Value}", MapRateCardToDto(rateCard));
    }

    private static async Task<Results<Ok<RateCardDto>, NotFound, BadRequest<CurrencyInvalidRefusal>>> UpdateRateCard(
        string id,
        HttpContext context,
        [FromQuery] string tenantId,
        [FromBody] CreateRateCardRequest body,
        [FromServices] IRateCardStore store,
        [FromServices] IAuditService audit,
        CancellationToken ct)
    {
        if (!Iso4217.TryCanonicalize(body.Currency, out var currency))
            return TypedResults.BadRequest(CurrencyInvalidRefusal.For(body.Currency));

        var tid = new TenantId(tenantId);
        var existing = await store.GetByIdAsync(tid, EntityId.From(id), ct);
        if (existing is null)
            return TypedResults.NotFound();

        var updated = new RateCard
        {
            RateCardId = existing.RateCardId,
            TenantId = existing.TenantId,
            Name = body.Name,
            Currency = currency,
            EffectiveFrom = body.EffectiveFrom.ToUtcInstant(),
            EffectiveTo = body.EffectiveTo.ToUtcInstant(),
            IsDefault = body.IsDefault,
            Rates = body.Rates.Select(MapDtoToRateEntry).ToList(),
        };

        await store.SaveAsync(updated, ct);

        // BILL-001: emit audit on update with before/after snapshot.
        await audit.RecordAsync(
            tid,
            category: "billing",
            action: BillingAuditEventTypes.RateCardUpdated,
            severity: "warning",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: id,
            targetType: "rate_card",
            changes: AuditChanges.Of(
                before: new RateCardAudit(Name: existing.Name, Currency: existing.Currency, IsDefault: existing.IsDefault, RateCount: existing.Rates.Count),
                after: new RateCardAudit(Name: updated.Name, Currency: updated.Currency, IsDefault: updated.IsDefault, RateCount: updated.Rates.Count), ApiJsonContext.Default.RateCardAudit),
            metadata: BuildMetadata(context, tenantId),
            ct: ct);

        return TypedResults.Ok(MapRateCardToDto(updated));
    }

    private static async Task<IResult> DeleteRateCard(
        string id,
        HttpContext context,
        [FromQuery] string tenantId,
        [FromServices] IRateCardStore store,
        [FromServices] IAuditService audit,
        CancellationToken ct)
    {
        var tid = new TenantId(tenantId);
        var existing = await store.GetByIdAsync(tid, EntityId.From(id), ct);

        await store.DeleteAsync(tid, EntityId.From(id), ct);

        // BILL-001: emit audit on delete (severity critical — destructive action).
        await audit.RecordAsync(
            tid,
            category: "billing",
            action: BillingAuditEventTypes.RateCardDeleted,
            severity: "critical",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: id,
            targetType: "rate_card",
            changes: existing is null
                ? null
                : AuditChanges.Of(
                    before: new RateCardAudit(Name: existing.Name, Currency: existing.Currency, IsDefault: existing.IsDefault),
                    after: null, ApiJsonContext.Default.RateCardAudit),
            metadata: BuildMetadata(context, tenantId),
            ct: ct);

        return Results.NoContent();
    }

    // ─── Invoice Handlers ────────────────────────────────────────────────────────

    private static async Task<Ok<List<InvoiceDto>>> ListInvoices(
        [FromQuery] string tenantId,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        [FromServices] IInvoiceStore store,
        CancellationToken ct)
    {
        var invoices = await store.ListAsync(new TenantId(tenantId), page ?? 1, pageSize ?? 20, ct);
        return TypedResults.Ok(invoices.Select(MapInvoiceToDto).ToList());
    }

    private static async Task<IResult> GenerateInvoice(
        HttpContext context,
        [FromQuery] string tenantId,
        [FromBody] GenerateInvoiceRequest body,
        [FromServices] ITenantStore tenantStore,
        [FromServices] IInvoiceGenerationService generator,
        [FromServices] IInvoiceStore store,
        [FromServices] IAuditService audit,
        CancellationToken ct)
    {
        if ((await tenantStore.GetAsync(tenantId, ct))?.Status == TenantStatus.Deleted)
            return Results.Conflict(new ErrorResponse(TenantLifecycleRefusals.Deleted));

        Invoice invoice;
        try
        {
            invoice = await generator.GenerateAsync(new TenantId(tenantId), body.PeriodStart.ToUtcInstant(), body.PeriodEnd.ToUtcInstant(), ct);
        }
        catch (InvalidOperationException ex)
        {
            RejectedRequestLog.Write(context, "invoice-generation", ex);
            return Results.BadRequest(new ErrorResponse(
                "The invoice could not be generated for this period: the tenant has no active rate card."));
        }

        await store.SaveAsync(invoice, ct);

        // BILL-001: emit audit on invoice generation.
        await audit.RecordAsync(
            new TenantId(tenantId),
            category: "billing",
            action: BillingAuditEventTypes.InvoiceGenerated,
            severity: "warning",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: invoice.InvoiceId.Value,
            targetType: "invoice",
            changes: AuditChanges.Of(
                before: null,
                after: new InvoiceAudit(
                    PeriodStart: invoice.PeriodStart,
                    PeriodEnd: invoice.PeriodEnd,
                    Currency: invoice.Currency,
                    Total: invoice.Total,
                    Status: invoice.Status.ToString()), ApiJsonContext.Default.InvoiceAudit),
            metadata: BuildMetadata(context, tenantId),
            ct: ct);

        return Results.Created($"/management/invoices/{invoice.InvoiceId.Value}", MapInvoiceToDto(invoice));
    }

    private static async Task<Results<Ok<InvoiceDto>, NotFound>> GetInvoice(
        string id,
        [FromQuery] string tenantId,
        [FromServices] IInvoiceStore store,
        CancellationToken ct)
    {
        var invoice = await store.GetByIdAsync(new TenantId(tenantId), EntityId.From(id), ct);
        return invoice is null ? TypedResults.NotFound() : TypedResults.Ok(MapInvoiceToDto(invoice));
    }

    private static async Task<Results<Ok<StatusUpdateResponse>, NotFound, Conflict<ErrorResponse>>> IssueInvoice(
        string id,
        HttpContext context,
        [FromQuery] string tenantId,
        [FromServices] ITenantStore tenantStore,
        [FromServices] IInvoiceStore store,
        [FromServices] IAuditService audit,
        [FromServices] IClock clock,
        [FromServices] IOptions<DunningConfig> dunningConfig,
        CancellationToken ct)
    {
        var tid = new TenantId(tenantId);
        var invoice = await store.GetByIdAsync(tid, EntityId.From(id), ct);
        if (invoice is null)
            return TypedResults.NotFound();

        if ((await tenantStore.GetAsync(tenantId, ct))?.Status == TenantStatus.Deleted)
            return TypedResults.Conflict(new ErrorResponse(TenantLifecycleRefusals.Deleted));

        var statusBefore = invoice.Status;

        // Stamp issuance + a due date derived from the configured payment term so the
        // dunning cycle (which skips invoices whose DueDate is null) can observe it.
        // SaveAsync (not UpdateStatusAsync) carries DueDate/IssuedAt through to storage.
        var now = clock.UtcNow;
        invoice.Status = InvoiceStatus.Issued;
        invoice.IssuedAt = now;
        invoice.DueDate = now.AddDays(dunningConfig.Value.PaymentTermDays);
        await store.SaveAsync(invoice, ct);

        // BILL-001: emit audit on invoice issue.
        await audit.RecordAsync(
            tid,
            category: "billing",
            action: BillingAuditEventTypes.InvoiceIssued,
            severity: "warning",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: id,
            targetType: "invoice",
            changes: AuditChanges.Of(
                before: new InvoiceAudit(Status: statusBefore.ToString()),
                after: new InvoiceAudit(Status: InvoiceStatus.Issued.ToString()), ApiJsonContext.Default.InvoiceAudit),
            metadata: BuildMetadata(context, tenantId),
            ct: ct);

        return TypedResults.Ok(new StatusUpdateResponse(id, "Issued"));
    }

    // ─── Usage Handlers ──────────────────────────────────────────────────────────

    private static async Task<Ok<List<UsageSummaryDto>>> GetUsageSummary(
        string tenantId,
        DateRangeStart? from,
        DateRangeExclusiveEnd? until,
        [FromServices] IUsageRecordStore store,
        [FromServices] IClock clock,
        CancellationToken ct)
    {
        var now = clock.UtcNow;
        var effectiveFrom = from.ToUtcInstant() ?? new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var effectiveUntil = until.ToUtcInstant() ?? now;

        var summaries = await store.GetSummaryAsync(new TenantId(tenantId), effectiveFrom, effectiveUntil, ct);
        return TypedResults.Ok(summaries.Select(MapSummaryToDto).ToList());
    }

    private static async Task<Results<Ok<List<UsageRecordDto>>, BadRequest<ErrorResponse>>> GetUsageDetails(
        string tenantId,
        DateRangeStart? from,
        DateRangeExclusiveEnd? until,
        [FromQuery] string? type,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        [FromServices] IUsageRecordStore store,
        [FromServices] IClock clock,
        CancellationToken ct)
    {
        var now = clock.UtcNow;
        var effectiveFrom = from.ToUtcInstant() ?? new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var effectiveUntil = until.ToUtcInstant() ?? now;

        UsageType? typeFilter = null;
        if (!string.IsNullOrEmpty(type))
        {
            if (!Enum.TryParse<UsageType>(type, out var parsed))
                return TypedResults.BadRequest(new ErrorResponse($"Unknown usage type: {type}"));
            typeFilter = parsed;
        }

        var records = await store.ListAsync(new TenantId(tenantId), effectiveFrom, effectiveUntil, typeFilter, page ?? 1, pageSize ?? 50, ct);
        return TypedResults.Ok(records.Select(MapRecordToDto).ToList());
    }

    // ─── Quota Handlers ──────────────────────────────────────────────────────────

    private static async Task<Ok<QuotaStatusDto>> GetQuotaStatus(
        string tenantId,
        [FromServices] IQuotaEnforcementService service,
        CancellationToken ct)
    {
        var status = await service.GetQuotaStatusAsync(new TenantId(tenantId), ct);

        return TypedResults.Ok(new QuotaStatusDto(
            status.TenantId.Value,
            status.Quota is not null ? MapQuotaToDto(status.Quota) : null,
            status.CurrentUsage.Select(MapSummaryToDto).ToList()));
    }

    private static async Task<Results<Ok<QuotaDto>, BadRequest<ErrorResponse>>> UpdateQuota(
        string tenantId,
        HttpContext context,
        [FromBody] UpdateQuotaRequest body,
        [FromServices] ITenantQuotaStore store,
        [FromServices] IAuditService audit,
        CancellationToken ct)
    {
        if (body.QuotaAction is not null && !Enum.TryParse<QuotaAction>(body.QuotaAction, out _))
            return TypedResults.BadRequest(new ErrorResponse($"Unknown quota action: {body.QuotaAction}"));

        var tid = new TenantId(tenantId);
        var existing = await store.GetAsync(tid, ct);

        var quota = new TenantQuota
        {
            TenantId = tid,
            MaxConcurrentChannels = body.MaxConcurrentChannels ?? existing?.MaxConcurrentChannels ?? 100,
            MaxActiveCampaigns = body.MaxActiveCampaigns ?? existing?.MaxActiveCampaigns ?? 10,
            MaxMonthlyVoiceMinutes = body.MaxMonthlyVoiceMinutes ?? existing?.MaxMonthlyVoiceMinutes,
            MaxMonthlyMessages = body.MaxMonthlyMessages ?? existing?.MaxMonthlyMessages,
            MaxStorageBytes = body.MaxStorageBytes ?? existing?.MaxStorageBytes,
            MaxActiveAgents = body.MaxActiveAgents ?? existing?.MaxActiveAgents,
            QuotaAction = body.QuotaAction is not null
                ? Enum.Parse<QuotaAction>(body.QuotaAction)
                : existing?.QuotaAction ?? QuotaAction.Warn,
        };

        await store.UpsertAsync(quota, ct);

        // BILL-001: emit audit on quota update.
        await audit.RecordAsync(
            tid,
            category: "billing",
            action: BillingAuditEventTypes.TenantQuotaUpdated,
            severity: "warning",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: tenantId,
            targetType: "tenant",
            changes: AuditChanges.Of(
                before: existing is null
                    ? null
                    : new TenantQuotaAudit(
                        MaxConcurrentChannels: existing.MaxConcurrentChannels,
                        MaxActiveCampaigns: existing.MaxActiveCampaigns,
                        MaxMonthlyVoiceMinutes: existing.MaxMonthlyVoiceMinutes,
                        MaxMonthlyMessages: existing.MaxMonthlyMessages,
                        MaxStorageBytes: existing.MaxStorageBytes,
                        MaxActiveAgents: existing.MaxActiveAgents,
                        QuotaAction: existing.QuotaAction.ToString()),
                after: new TenantQuotaAudit(
                    MaxConcurrentChannels: quota.MaxConcurrentChannels,
                    MaxActiveCampaigns: quota.MaxActiveCampaigns,
                    MaxMonthlyVoiceMinutes: quota.MaxMonthlyVoiceMinutes,
                    MaxMonthlyMessages: quota.MaxMonthlyMessages,
                    MaxStorageBytes: quota.MaxStorageBytes,
                    MaxActiveAgents: quota.MaxActiveAgents,
                    QuotaAction: quota.QuotaAction.ToString()), ApiJsonContext.Default.TenantQuotaAudit),
            metadata: BuildMetadata(context, tenantId),
            ct: ct);

        return TypedResults.Ok(MapQuotaToDto(quota));
    }

    // ─── Dunning Handlers ────────────────────────────────────────────────────────

    /// <summary>
    /// partner-channel-pilot-fixes (design D16): Verbara never runs dunning on a Customer whose parent is a Partner —
    /// the Partner bills it outside Verbara. The 409 body when <paramref name="tenantId"/> is such a Customer, decided
    /// before any dunning record is read or written; null otherwise (a missing tenant keeps its 404 through the
    /// record lookup). Pay stays allowed: it ends dunning.
    /// </summary>
    private static async Task<DunningPartnerCustomerRefusal?> PartnerCustomerRefusalAsync(
        string tenantId, ITenantStore tenantStore, CancellationToken ct) =>
        await PartnerHierarchy.GetBillingPartnerAsync(tenantStore, tenantId, ct) is { } partner
            ? DunningPartnerCustomerRefusal.For(tenantId, partner.TenantId)
            : null;

    private static async Task<Results<Ok<DunningRecordDto>, NotFound, Conflict<DunningPartnerCustomerRefusal>>> GetDunning(
        string id,
        [FromServices] IDunningStore dunningStore,
        [FromServices] ITenantStore tenantStore,
        CancellationToken ct)
    {
        if (await PartnerCustomerRefusalAsync(id, tenantStore, ct) is { } refusal)
            return TypedResults.Conflict(refusal);

        var record = await dunningStore.GetActiveAsync(id, ct);
        return record is null
            ? TypedResults.NotFound()
            : TypedResults.Ok(new DunningRecordDto(
                record.DunningId,
                record.TenantId,
                record.InvoiceId,
                record.CurrentStage.ToString(),
                record.StartedAt,
                record.EscalatedAt,
                record.ResolvedAt,
                record.IsPaused,
                record.IsActive));
    }

    private static async Task<Results<Ok<DunningRecordDto>, NotFound, Conflict<DunningPartnerCustomerRefusal>>> PauseDunning(
        string id,
        HttpContext context,
        [FromServices] IDunningStore dunningStore,
        [FromServices] ITenantStore tenantStore,
        [FromServices] IAuditService audit,
        CancellationToken ct)
    {
        if (await PartnerCustomerRefusalAsync(id, tenantStore, ct) is { } refusal)
            return TypedResults.Conflict(refusal);

        var record = await dunningStore.GetActiveAsync(id, ct);
        if (record is null)
            return TypedResults.NotFound();

        var wasPaused = record.IsPaused;
        record.IsPaused = !record.IsPaused;
        await dunningStore.UpsertAsync(record, ct);

        // BILL-001: emit audit on dunning pause toggle.
        await audit.RecordAsync(
            new TenantId(id),
            category: "billing",
            action: BillingAuditEventTypes.DunningPaused,
            severity: "warning",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: id,
            targetType: "tenant",
            changes: AuditChanges.Of(
                before: new DunningAudit(IsPaused: wasPaused),
                after: new DunningAudit(IsPaused: record.IsPaused), ApiJsonContext.Default.DunningAudit),
            metadata: BuildMetadataWithDunning(context, id, record.DunningId),
            ct: ct);

        return TypedResults.Ok(new DunningRecordDto(
            record.DunningId,
            record.TenantId,
            record.InvoiceId,
            record.CurrentStage.ToString(),
            record.StartedAt,
            record.EscalatedAt,
            record.ResolvedAt,
            record.IsPaused,
            record.IsActive));
    }

    /// <summary>
    /// R5.3 Phase A — Task A.7. Explicit mirror of <see cref="PauseDunning"/>
    /// that always clears the paused flag (vs the legacy toggle semantics) and
    /// emits a <c>billing.dunning.resumed</c> audit entry. Frontend S4.2
    /// (Phase B B.2) uses this dedicated action to restore dunning processing
    /// after a hold period.
    /// </summary>
    private static async Task<Results<Ok<DunningRecordDto>, NotFound, Conflict<DunningPartnerCustomerRefusal>>> ResumeDunning(
        string id,
        HttpContext context,
        [FromServices] IDunningStore dunningStore,
        [FromServices] ITenantStore tenantStore,
        [FromServices] IAuditService audit,
        CancellationToken ct)
    {
        if (await PartnerCustomerRefusalAsync(id, tenantStore, ct) is { } refusal)
            return TypedResults.Conflict(refusal);

        var record = await dunningStore.GetActiveAsync(id, ct);
        if (record is null)
            return TypedResults.NotFound();

        var wasPaused = record.IsPaused;
        record.IsPaused = false;
        await dunningStore.UpsertAsync(record, ct);

        await audit.RecordAsync(
            new TenantId(id),
            category: "billing",
            action: BillingAuditEventTypes.DunningResumed,
            severity: "info",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: id,
            targetType: "tenant",
            changes: AuditChanges.Of(
                before: new DunningAudit(IsPaused: wasPaused),
                after: new DunningAudit(IsPaused: record.IsPaused), ApiJsonContext.Default.DunningAudit),
            metadata: BuildMetadataWithDunning(context, id, record.DunningId),
            ct: ct);

        return TypedResults.Ok(new DunningRecordDto(
            record.DunningId,
            record.TenantId,
            record.InvoiceId,
            record.CurrentStage.ToString(),
            record.StartedAt,
            record.EscalatedAt,
            record.ResolvedAt,
            record.IsPaused,
            record.IsActive));
    }

    private static async Task<Results<Ok<MessageResponse>, BadRequest<ErrorResponse>, NotFound, Conflict<ErrorResponse>>> PayInvoice(
        string invoiceId,
        HttpContext context,
        [FromQuery] string tenantId,
        [FromServices] IInvoiceStore invoiceStore,
        [FromServices] IDunningStore dunningStore,
        [FromServices] ITenantStore tenantStore,
        [FromServices] TenantTierCache tierCache,
        [FromServices] FeatureGateCache featureGateCache,
        [FromServices] IAuditService audit,
        CancellationToken ct)
    {
        // BILL-002: validate invoice id shape before hitting the store.
        if (!EntityId.IsValid(invoiceId))
            return TypedResults.BadRequest(new ErrorResponse("Invalid invoiceId."));

        // BILL-002: require ?tenantId= and assert it matches the dunning record below.
        if (string.IsNullOrWhiteSpace(tenantId))
            return TypedResults.BadRequest(new ErrorResponse("Query parameter 'tenantId' is required."));

        var dunningRecord = await dunningStore.GetByInvoiceAsync(invoiceId, ct);
        if (dunningRecord is null)
            return TypedResults.NotFound();

        // BILL-002: emit pay-attempted audit + reject if the caller-supplied
        // tenantId disagrees with the dunning record's tenant. Audit goes to
        // the SPOOFED tenant so the foreign tenant admin sees the attempt.
        if (!string.Equals(dunningRecord.TenantId, tenantId, StringComparison.Ordinal))
        {
            await audit.RecordAsync(
                new TenantId(tenantId),
                category: "billing",
                action: BillingAuditEventTypes.InvoicePayAttempted,
                severity: "warning",
                actorId: ResolveActor(context),
                actorType: "user",
                targetId: invoiceId,
                targetType: "invoice",
                metadata: BuildMetadataWithExtras(
                    context,
                    tenantId,
                    ("dunning_record_tenant_id", dunningRecord.TenantId),
                    ("reason", "tenant_id_mismatch")),
                ct: ct);

            return TypedResults.BadRequest(new ErrorResponse(
                "tenantId does not match the dunning record's tenant."));
        }

        var invoice = await invoiceStore.GetByIdAsync(
            new TenantId(dunningRecord.TenantId),
            EntityId.From(invoiceId),
            ct);

        if (invoice is null)
            return TypedResults.NotFound();

        var paymentStatusBefore = invoice.PaymentStatus;
        var invoiceStatusBefore = invoice.Status;
        var tenantStatusBefore = (await tenantStore.GetAsync(dunningRecord.TenantId, ct))?.Status;

        // deleted-tenant-stays-deleted: a Deleted tenant is terminal, so its invoice is not marked paid, its record
        // stays open and nothing is audited — all before the first write.
        if (tenantStatusBefore == TenantStatus.Deleted)
            return TypedResults.Conflict(new ErrorResponse(TenantLifecycleRefusals.Deleted));

        invoice.Status = InvoiceStatus.Paid;
        invoice.PaymentStatus = PaymentStatus.Current;
        invoice.PaidAt = DateTimeOffset.UtcNow;
        await invoiceStore.SaveAsync(invoice, ct);

        dunningRecord.IsActive = false;
        dunningRecord.ResolvedAt = DateTimeOffset.UtcNow;
        await dunningStore.UpsertAsync(dunningRecord, ct);

        await tenantStore.UpdateStatusAsync(dunningRecord.TenantId, TenantStatus.Active, ct);
        tierCache.Remove(dunningRecord.TenantId);
        featureGateCache.Remove(dunningRecord.TenantId);

        // BILL-001: emit audit on successful pay — captures BOTH payment-status
        // and tenant-status flips because both mutate inside this handler.
        await audit.RecordAsync(
            new TenantId(dunningRecord.TenantId),
            category: "billing",
            action: BillingAuditEventTypes.InvoicePaid,
            severity: "warning",
            actorId: ResolveActor(context),
            actorType: "user",
            targetId: invoiceId,
            targetType: "invoice",
            changes: AuditChanges.Of(
                before: new PaymentRecoveryAudit(
                    PaymentStatus: paymentStatusBefore.ToString(),
                    InvoiceStatus: invoiceStatusBefore.ToString(),
                    TenantStatus: tenantStatusBefore?.ToString() ?? "unknown"),
                after: new PaymentRecoveryAudit(
                    PaymentStatus: PaymentStatus.Current.ToString(),
                    InvoiceStatus: InvoiceStatus.Paid.ToString(),
                    TenantStatus: TenantStatus.Active.ToString()), ApiJsonContext.Default.PaymentRecoveryAudit),
            metadata: BuildMetadataWithExtras(
                context,
                dunningRecord.TenantId,
                ("dunning_id", dunningRecord.DunningId)),
            ct: ct);

        return TypedResults.Ok(new MessageResponse("Invoice marked as paid"));
    }

    // ─── Audit Helpers ───────────────────────────────────────────────────────────

    private static string ResolveActor(HttpContext context) =>
        context.User.FindFirst("user_id")?.Value
        ?? context.User.FindFirst("sub")?.Value
        ?? "system";

    private static Dictionary<string, string> BuildMetadata(
        HttpContext context, string tenantId)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ip"] = context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            ["endpoint"] = context.Request.Path.Value ?? "",
            ["tenant_id"] = tenantId,
        };
    }

    private static Dictionary<string, string> BuildMetadataWithDunning(
        HttpContext context, string tenantId, string dunningId)
    {
        var dict = BuildMetadata(context, tenantId);
        dict["dunning_id"] = dunningId;
        return dict;
    }

    private static Dictionary<string, string> BuildMetadataWithExtras(
        HttpContext context, string tenantId, params (string Key, string Value)[] extras)
    {
        var dict = BuildMetadata(context, tenantId);
        foreach (var (key, value) in extras)
            dict[key] = value;
        return dict;
    }

    // ─── Mapping Helpers ─────────────────────────────────────────────────────────

    private static RateCardDto MapRateCardToDto(RateCard rc) => new(
        rc.RateCardId.Value, rc.TenantId.Value, rc.Name, rc.Currency,
        rc.EffectiveFrom, rc.EffectiveTo, rc.IsDefault,
        rc.Rates.Select(MapRateEntryToDto).ToList());

    private static RateEntryDto MapRateEntryToDto(RateEntry re) => new(
        re.UsageType.ToString(), re.UnitPrice, re.IncludedQuantity,
        re.Tiers?.Select(t => new RateTierDto(t.FromQuantity, t.ToQuantity, t.UnitPrice)).ToList());

    private static RateEntry MapDtoToRateEntry(RateEntryDto dto) => new()
    {
        UsageType = Enum.Parse<UsageType>(dto.UsageType),
        UnitPrice = dto.UnitPrice,
        IncludedQuantity = dto.IncludedQuantity,
        Tiers = dto.Tiers?.Select(t => new RateTier
        {
            FromQuantity = t.FromQuantity,
            ToQuantity = t.ToQuantity,
            UnitPrice = t.UnitPrice,
        }).ToList(),
    };

    private static InvoiceDto MapInvoiceToDto(Invoice inv) => new(
        inv.InvoiceId.Value, inv.TenantId.Value, inv.PeriodStart, inv.PeriodEnd,
        inv.Currency, inv.LineItems.Select(MapLineItemToDto).ToList(),
        inv.Subtotal, inv.Tax, inv.Total, inv.Status.ToString(),
        inv.GeneratedAt, inv.IssuedAt, inv.PaidAt,
        inv.PaymentStatus.ToString(), inv.DueDate);

    private static InvoiceLineItemDto MapLineItemToDto(InvoiceLineItem li) => new(
        li.UsageType.ToString(), li.Description, li.Quantity, li.UnitPrice,
        li.Amount, li.IncludedQuantity, li.OverageQuantity);

    private static UsageSummaryDto MapSummaryToDto(UsageSummary s) => new(
        s.UsageType.ToString(), s.TotalQuantity, s.RecordCount,
        s.PeriodStart, s.PeriodEnd, s.LastUpdatedAt);

    private static UsageRecordDto MapRecordToDto(UsageRecord r) => new(
        r.RecordId.Value, r.UsageType.ToString(), r.Quantity, r.Unit.ToString(),
        r.Channel, r.ReferenceId, r.RecordedAt);

    private static QuotaDto MapQuotaToDto(TenantQuota q) => new(
        q.MaxConcurrentChannels, q.MaxActiveCampaigns,
        q.MaxMonthlyVoiceMinutes, q.MaxMonthlyMessages,
        q.MaxStorageBytes, q.MaxActiveAgents, q.QuotaAction.ToString());
}

// ─── DTOs ─────────────────────────────────────────────────────────────────────

// Rate Cards
internal sealed record RateCardDto(
    string RateCardId, string TenantId, string Name, string Currency,
    DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo,
    bool IsDefault, IReadOnlyList<RateEntryDto> Rates);

internal sealed record RateEntryDto(
    string UsageType, decimal UnitPrice, decimal IncludedQuantity,
    IReadOnlyList<RateTierDto>? Tiers);

internal sealed record RateTierDto(decimal FromQuantity, decimal? ToQuantity, decimal UnitPrice);

internal sealed record CreateRateCardRequest(
    string Name, string Currency, DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo, bool IsDefault, IReadOnlyList<RateEntryDto> Rates);

// Invoices
internal sealed record InvoiceDto(
    string InvoiceId, string TenantId, DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd,
    string Currency, IReadOnlyList<InvoiceLineItemDto> LineItems,
    decimal Subtotal, decimal Tax, decimal Total,
    string Status, DateTimeOffset GeneratedAt, DateTimeOffset? IssuedAt, DateTimeOffset? PaidAt,
    string PaymentStatus, DateTimeOffset? DueDate);

internal sealed record InvoiceLineItemDto(
    string UsageType, string Description, decimal Quantity, decimal UnitPrice,
    decimal Amount, decimal IncludedQuantity, decimal OverageQuantity);

internal sealed record GenerateInvoiceRequest(DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd);

// Usage
internal sealed record UsageSummaryDto(
    string UsageType, decimal TotalQuantity, int RecordCount,
    DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd, DateTimeOffset LastUpdatedAt);

internal sealed record UsageRecordDto(
    string RecordId, string UsageType, decimal Quantity, string Unit,
    string? Channel, string? ReferenceId, DateTimeOffset RecordedAt);

// Quotas
internal sealed record QuotaStatusDto(
    string TenantId, QuotaDto? Quota, IReadOnlyList<UsageSummaryDto> CurrentUsage);

internal sealed record QuotaDto(
    int MaxConcurrentChannels, int MaxActiveCampaigns,
    long? MaxMonthlyVoiceMinutes, long? MaxMonthlyMessages,
    long? MaxStorageBytes, int? MaxActiveAgents, string QuotaAction);

internal sealed record UpdateQuotaRequest(
    int? MaxConcurrentChannels = null, int? MaxActiveCampaigns = null,
    long? MaxMonthlyVoiceMinutes = null, long? MaxMonthlyMessages = null,
    long? MaxStorageBytes = null, int? MaxActiveAgents = null, string? QuotaAction = null);

// Dunning
internal sealed record DunningRecordDto(
    string DunningId,
    string TenantId,
    string InvoiceId,
    string CurrentStage,
    DateTimeOffset StartedAt,
    DateTimeOffset? EscalatedAt,
    DateTimeOffset? ResolvedAt,
    bool IsPaused,
    bool IsActive);
