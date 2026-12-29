using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;

namespace Verbara.Platform.Storage.InMemory;

/// <summary>
/// Dev/test mirror of <c>PostgresTenantBillingSettlementWriter</c> (tenant-delete-settles-billing, design D3). Under one
/// lock it closes the rows, builds every entry, then appends them all in one step. On a failure before that step it puts
/// back the rows it closed and rethrows. It works on the concrete in-memory stores, not on their interfaces: the undo
/// must pass the guard that keeps a closed row closed.
/// </summary>
internal sealed class InMemoryTenantBillingSettlementWriter : ITenantBillingSettlementWriter
{
    private readonly InMemoryInvoiceStore _invoices;
    private readonly InMemoryDunningStore _dunning;
    private readonly InMemoryAuditStore _audit;
    private readonly Action<AuditEntry>? _beforeEntryWritten;
    private readonly Lock _gate = new();

    public InMemoryTenantBillingSettlementWriter(
        InMemoryInvoiceStore invoices, InMemoryDunningStore dunning, InMemoryAuditStore audit)
        : this(invoices, dunning, audit, beforeEntryWritten: null)
    {
    }

    /// <summary>For tests: <paramref name="beforeEntryWritten"/> receives each entry before it is written.</summary>
    internal InMemoryTenantBillingSettlementWriter(
        InMemoryInvoiceStore invoices,
        InMemoryDunningStore dunning,
        InMemoryAuditStore audit,
        Action<AuditEntry>? beforeEntryWritten)
    {
        _invoices = invoices;
        _dunning = dunning;
        _audit = audit;
        _beforeEntryWritten = beforeEntryWritten;
    }

    // Synchronous throughout (a Lock.Scope cannot span an await), so a failure is thrown from the call itself.
    public Task SettleAsync(
        TenantId tenantId,
        bool writeOffIssued,
        DateTimeOffset closedAt,
        Func<ClosedDunningRecord, AuditEntry> dunningEntry,
        Func<VoidedInvoice, AuditEntry> invoiceEntry,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dunningEntry);
        ArgumentNullException.ThrowIfNull(invoiceEntry);

        using (_gate.EnterScope())
        {
            ct.ThrowIfCancellationRequested();
            var records = _dunning.CloseActive(tenantId.Value, closedAt);
            var invoices = _invoices.VoidOpen(tenantId, writeOffIssued);
            try
            {
                var entries = new List<AuditEntry>(records.Count + invoices.Count);
                foreach (var (_, after) in records)
                    entries.Add(dunningEntry(new ClosedDunningRecord(after.DunningId, after.InvoiceId, after.CurrentStage)));
                foreach (var (before, after) in invoices)
                    entries.Add(invoiceEntry(new VoidedInvoice(before.InvoiceId, before.Status, before.PaymentStatus, after.PaymentStatus)));

                foreach (var entry in entries)
                {
                    _beforeEntryWritten?.Invoke(entry);
                    ct.ThrowIfCancellationRequested();
                }

                _audit.Append(tenantId, entries);
            }
            catch
            {
                foreach (var (before, _) in records)
                    _dunning.Restore(before);
                foreach (var (before, _) in invoices)
                    _invoices.Restore(before);
                throw;
            }
        }

        return Task.CompletedTask;
    }
}
