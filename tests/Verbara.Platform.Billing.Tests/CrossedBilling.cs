using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.InMemory;

namespace Verbara.Platform.Billing.Tests;

/// <summary>The read of a worker cycle right after which <see cref="CrossedBilling"/> settles the tenant.</summary>
public enum SettleAfter
{
    Never,
    InvoiceList,
    ActiveRecordList,
    InvoiceRead,
}

/// <summary>
/// The real in-memory billing stores of one tenant, whose delete settles its billing right after a chosen read of the
/// worker: the worker then writes from a copy it read before the close (tenant-delete-settles-billing, design D4).
/// </summary>
internal sealed class CrossedBilling : IInvoiceStore, IDunningStore
{
    private readonly InMemoryInvoiceStore _invoices = new();
    private readonly InMemoryDunningStore _dunning = new();
    private readonly InMemoryTenantBillingSettlementWriter _writer;
    private readonly TenantId _tenant;
    private readonly DateTimeOffset _closedAt;
    private readonly SettleAfter _settleAfter;

    public CrossedBilling(string tenantId, DateTimeOffset closedAt, SettleAfter settleAfter = SettleAfter.Never)
    {
        _tenant = new TenantId(tenantId);
        _closedAt = closedAt;
        _settleAfter = settleAfter;
        _writer = new InMemoryTenantBillingSettlementWriter(_invoices, _dunning, new InMemoryAuditStore());
    }

    /// <summary>What the worker tried to write, whether or not the store kept it.</summary>
    public List<(InvoiceStatus Status, PaymentStatus Payment)> InvoiceWrites { get; } = [];

    /// <summary>Whether the chosen read happened, so that the settlement crossed the worker.</summary>
    public bool Settled { get; private set; }

    /// <summary>The stores behind this one, for a host that also composes what writes to them directly.</summary>
    public InMemoryInvoiceStore InvoiceStore => _invoices;

    public InMemoryDunningStore DunningStore => _dunning;

    /// <summary>Stores a row without counting it as a write of the worker.</summary>
    public Task SeedAsync(Invoice invoice) => _invoices.SaveAsync(invoice, CancellationToken.None);

    public Task SeedAsync(DunningRecord record) => _dunning.UpsertAsync(record);

    public Task<Invoice?> StoredAsync(Invoice seeded) =>
        _invoices.GetByIdAsync(seeded.TenantId, seeded.InvoiceId, CancellationToken.None);

    public Task<DunningRecord?> StoredAsync(DunningRecord seeded) => _dunning.GetByInvoiceAsync(seeded.InvoiceId);

    public Task SettleAsync() => _writer.SettleAsync(
        _tenant,
        writeOffIssued: true,
        _closedAt,
        closed => Entry(BillingAuditEventTypes.DunningClosed, closed.DunningId),
        voided => Entry(BillingAuditEventTypes.InvoiceVoided, voided.InvoiceId.Value),
        CancellationToken.None);

    public async Task<IReadOnlyList<Invoice>> ListByStatusAsync(InvoiceStatus status, CancellationToken ct = default) =>
        await ThenSettleAsync(SettleAfter.InvoiceList, await _invoices.ListByStatusAsync(status, ct));

    public async Task<Invoice?> GetByIdAsync(TenantId tenantId, EntityId invoiceId, CancellationToken ct) =>
        await ThenSettleAsync(SettleAfter.InvoiceRead, await _invoices.GetByIdAsync(tenantId, invoiceId, ct));

    public async Task<IReadOnlyList<DunningRecord>> ListActiveAsync(CancellationToken ct = default) =>
        await ThenSettleAsync(SettleAfter.ActiveRecordList, await _dunning.ListActiveAsync(ct));

    public Task SaveAsync(Invoice invoice, CancellationToken ct)
    {
        InvoiceWrites.Add((invoice.Status, invoice.PaymentStatus));
        return _invoices.SaveAsync(invoice, ct);
    }

    public Task<IReadOnlyList<DunningPauseChange>> SetPausedAsync(
        string tenantId, bool isPaused, CancellationToken ct = default) => _dunning.SetPausedAsync(tenantId, isPaused, ct);

    public Task UpsertAsync(DunningRecord record, CancellationToken ct = default) => _dunning.UpsertAsync(record, ct);

    public Task UpdateStatusAsync(TenantId tenantId, EntityId invoiceId, InvoiceStatus status, CancellationToken ct) =>
        _invoices.UpdateStatusAsync(tenantId, invoiceId, status, ct);

    public Task<IReadOnlyList<Invoice>> ListAsync(TenantId tenantId, int page, int pageSize, CancellationToken ct) =>
        _invoices.ListAsync(tenantId, page, pageSize, ct);

    public Task<DunningRecord?> GetActiveAsync(string tenantId, CancellationToken ct = default) =>
        _dunning.GetActiveAsync(tenantId, ct);

    public Task<DunningRecord?> GetByInvoiceAsync(string invoiceId, CancellationToken ct = default) =>
        _dunning.GetByInvoiceAsync(invoiceId, ct);

    private async Task<T> ThenSettleAsync<T>(SettleAfter point, T read)
    {
        if (point == _settleAfter && !Settled)
        {
            Settled = true;
            await SettleAsync();
        }

        return read;
    }

    private AuditEntry Entry(string action, string target) => new()
    {
        EntryId = EntityId.New(),
        TenantId = _tenant,
        Action = action,
        Category = "billing",
        TargetId = target,
        OccurredAt = _closedAt,
    };
}
