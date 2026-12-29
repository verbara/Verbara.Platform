using Verbara.Platform.Api.Endpoints;
using Verbara.Platform.Api.Serialization;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Services;

/// <summary>Who deleted the tenant, as the <c>tenant.deleted</c> entry names it.</summary>
internal sealed record BillingSettlementCaller(string ActorId, string Ip, string Endpoint);

/// <summary>
/// Settles the billing of a <c>Deleted</c> tenant (tenant-delete-settles-billing, design D2 and D6): voids its open
/// invoices, closes its active dunning records and writes one audit entry for each, as one unit
/// (<see cref="ITenantBillingSettlementWriter"/>). Settling again closes only what is still open.
/// </summary>
/// <remarks>
/// An <c>Issued</c> invoice is also written off, except a Partner's Customer's: the Partner bills that debt outside
/// Verbara, so Verbara does not say it was given up. Each entry is built as <see cref="DefaultAuditService.RecordAsync"/>
/// builds one, v2 integrity hash included.
/// </remarks>
internal sealed class TenantBillingSettlement
{
    private const string Reason = "tenant_deleted";

    private readonly ITenantBillingSettlementWriter _writer;
    private readonly ITenantStore _tenants;
    private readonly IClock _clock;

    public TenantBillingSettlement(ITenantBillingSettlementWriter writer, ITenantStore tenants, IClock clock)
    {
        _writer = writer;
        _tenants = tenants;
        _clock = clock;
    }

    /// <summary>Settles <paramref name="tenantId"/>. A failure throws, with nothing closed and no entry written.</summary>
    public async Task SettleAsync(TenantId tenantId, BillingSettlementCaller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var partnerCustomer = await PartnerHierarchy.IsPartnerCustomerAsync(_tenants, tenantId.Value, ct);
        var now = _clock.UtcNow;

        await _writer.SettleAsync(
            tenantId,
            writeOffIssued: !partnerCustomer,
            closedAt: now,
            dunningEntry: record => DunningClosed(tenantId, caller, record, now),
            invoiceEntry: invoice => InvoiceVoided(tenantId, caller, invoice, partnerCustomer, now),
            ct);
    }

    private static AuditEntry DunningClosed(
        TenantId tenantId, BillingSettlementCaller caller, ClosedDunningRecord record, DateTimeOffset now)
    {
        var stage = record.CurrentStage.ToString();
        var metadata = MetadataOf(caller);
        metadata["dunning_id"] = record.DunningId;
        return Build(
            tenantId, BillingAuditEventTypes.DunningClosed, caller, tenantId.Value, "tenant", now,
            AuditChanges.Of(
                before: new DunningCloseAudit(IsActive: true, stage),
                after: new DunningCloseAudit(IsActive: false, stage), ApiJsonContext.Default.DunningCloseAudit),
            metadata);
    }

    private static AuditEntry InvoiceVoided(
        TenantId tenantId, BillingSettlementCaller caller, VoidedInvoice invoice, bool partnerCustomer, DateTimeOffset now)
    {
        var metadata = MetadataOf(caller);
        if (partnerCustomer)
            metadata["partner_customer"] = "true";
        return Build(
            tenantId, BillingAuditEventTypes.InvoiceVoided, caller, invoice.InvoiceId.Value, "invoice", now,
            AuditChanges.Of(
                before: new InvoiceAudit(
                    Status: invoice.PreviousStatus.ToString(), PaymentStatus: invoice.PreviousPaymentStatus.ToString()),
                after: new InvoiceAudit(
                    Status: InvoiceStatus.Void.ToString(), PaymentStatus: invoice.PaymentStatus.ToString()),
                ApiJsonContext.Default.InvoiceAudit),
            metadata);
    }

    private static Dictionary<string, string> MetadataOf(BillingSettlementCaller caller) => new(StringComparer.Ordinal)
    {
        ["ip"] = caller.Ip,
        ["endpoint"] = caller.Endpoint,
        ["reason"] = Reason,
    };

    private static AuditEntry Build(
        TenantId tenantId,
        string action,
        BillingSettlementCaller caller,
        string targetId,
        string targetType,
        DateTimeOffset now,
        AuditChanges changes,
        Dictionary<string, string> metadata) => new()
    {
        EntryId = EntityId.New(),
        TenantId = tenantId,
        Action = action,
        Category = "billing",
        Severity = "warning",
        ActorId = caller.ActorId,
        ActorType = "user",
        TargetId = targetId,
        TargetType = targetType,
        Changes = changes,
        Metadata = metadata,
        OccurredAt = now,
        IntegrityHash = DefaultAuditService.ComputeIntegrityHashV2(
            tenantId, "user", caller.ActorId, action, targetType, targetId, now, retainUntil: null, metadata),
    };
}
