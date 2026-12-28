using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Billing;

/// <summary>
/// Closes the open billing of a deleted tenant together with the audit entry of each closure: either every closure and
/// its entry persist, or none does, so a retry closes everything and writes one entry for each.
/// </summary>
/// <remarks>
/// Implementations: <c>PostgresTenantBillingSettlementWriter</c> (one transaction on one connection of the data source
/// the invoice, dunning and audit stores share) and <c>InMemoryTenantBillingSettlementWriter</c> (one lock; the rows are
/// put back when the unit fails). If the audit store ever moves to a data source the billing stores do not share, this
/// contract cannot hold and must not fall back to separate writes.
/// </remarks>
public interface ITenantBillingSettlementWriter
{
    /// <summary>
    /// Closes every active dunning record of <paramref name="tenantId"/> and voids each of its <c>Draft</c> and
    /// <c>Issued</c> invoices, as one unit with the entries the two callbacks build. A row already closed, and another
    /// tenant's row, is not changed and gets no callback.
    /// </summary>
    /// <param name="tenantId">The deleted tenant.</param>
    /// <param name="writeOffIssued">
    /// Whether a voided <c>Issued</c> invoice also becomes <see cref="PaymentStatus.WrittenOff"/>; otherwise it keeps its
    /// payment status. A voided <c>Draft</c> always keeps it.
    /// </param>
    /// <param name="closedAt">The resolution time of each closed dunning record.</param>
    /// <param name="dunningEntry">Builds the entry of one closed record. Runs inside the unit: it must not call a store.</param>
    /// <param name="invoiceEntry">Builds the entry of one voided invoice. Runs inside the unit: it must not call a store.</param>
    /// <param name="ct">A cancellation before the unit is complete leaves everything as it was.</param>
    Task SettleAsync(
        TenantId tenantId,
        bool writeOffIssued,
        DateTimeOffset closedAt,
        Func<ClosedDunningRecord, AuditEntry> dunningEntry,
        Func<VoidedInvoice, AuditEntry> invoiceEntry,
        CancellationToken ct);
}

/// <summary>A dunning record a settlement closed. It keeps <paramref name="CurrentStage"/>.</summary>
public sealed record ClosedDunningRecord(string DunningId, string InvoiceId, TenantStatus CurrentStage);

/// <summary>An invoice a settlement voided: its status and payment status before, and its payment status now.</summary>
public sealed record VoidedInvoice(
    EntityId InvoiceId,
    InvoiceStatus PreviousStatus,
    PaymentStatus PreviousPaymentStatus,
    PaymentStatus PaymentStatus);
