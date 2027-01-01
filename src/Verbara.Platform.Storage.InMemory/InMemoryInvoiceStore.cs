using System.Collections.Concurrent;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;

namespace Verbara.Platform.Storage.InMemory;

public sealed class InMemoryInvoiceStore : IInvoiceStore
{
    // Each value is this store's own copy and is never changed in place: a write replaces it, a read copies it. Only so
    // can a write prepared from an earlier read be compared with what is stored (tenant-delete-settles-billing, D4).
    private readonly ConcurrentDictionary<(TenantId, EntityId), Invoice> _invoices = new();

    public Task SaveAsync(Invoice invoice, CancellationToken ct)
    {
        var copy = Copy(invoice);
        // A stored Void invoice stays as it is, as PostgresInvoiceStore's conflict branch leaves it.
        _invoices.AddOrUpdate(
            (invoice.TenantId, invoice.InvoiceId),
            copy,
            (_, stored) => stored.Status == InvoiceStatus.Void ? stored : copy);
        return Task.CompletedTask;
    }

    public Task<Invoice?> GetByIdAsync(TenantId tenantId, EntityId invoiceId, CancellationToken ct) =>
        Task.FromResult(_invoices.TryGetValue((tenantId, invoiceId), out var invoice) ? Copy(invoice) : null);

    public Task<IReadOnlyList<Invoice>> ListAsync(TenantId tenantId, int page, int pageSize, CancellationToken ct)
    {
        IReadOnlyList<Invoice> result = _invoices.Values
            .Where(i => i.TenantId == tenantId)
            .OrderByDescending(i => i.PeriodStart)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(Copy)
            .ToList();

        return Task.FromResult(result);
    }

    public Task UpdateStatusAsync(TenantId tenantId, EntityId invoiceId, InvoiceStatus status, CancellationToken ct)
    {
        var key = (tenantId, invoiceId);
        while (_invoices.TryGetValue(key, out var stored) && stored.Status != InvoiceStatus.Void)
        {
            var changed = Copy(stored);
            changed.Status = status;
            if (_invoices.TryUpdate(key, changed, stored))
                break;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Invoice>> ListByStatusAsync(InvoiceStatus status, CancellationToken ct = default)
    {
        var result = _invoices.Values
            .Where(i => i.Status == status)
            .Select(Copy)
            .ToList();
        return Task.FromResult<IReadOnlyList<Invoice>>(result);
    }

    /// <summary>
    /// Voids every <c>Draft</c> and <c>Issued</c> invoice of <paramref name="tenantId"/>, as
    /// <c>PostgresInvoiceStore.VoidOpenSql</c>; each is returned as it was and as it is now.
    /// </summary>
    internal IReadOnlyList<(Invoice Before, Invoice After)> VoidOpen(TenantId tenantId, bool writeOffIssued)
    {
        var voided = new List<(Invoice, Invoice)>();
        foreach (var key in _invoices.Keys.Where(k => k.Item1 == tenantId))
        {
            while (_invoices.TryGetValue(key, out var stored) && stored.Status is InvoiceStatus.Draft or InvoiceStatus.Issued)
            {
                var after = Copy(stored);
                after.Status = InvoiceStatus.Void;
                if (writeOffIssued && stored.Status == InvoiceStatus.Issued)
                    after.PaymentStatus = PaymentStatus.WrittenOff;
                if (_invoices.TryUpdate(key, after, stored))
                    voided.Add((stored, after));
            }
        }

        return voided;
    }

    /// <summary>
    /// Changes one stored invoice while <paramref name="applies"/> holds, and returns it as it was; null when it is not
    /// stored or the condition does not hold.
    /// </summary>
    internal Invoice? Change(TenantId tenantId, EntityId invoiceId, Func<Invoice, bool> applies, Action<Invoice> change)
    {
        var key = (tenantId, invoiceId);
        while (_invoices.TryGetValue(key, out var stored) && applies(stored))
        {
            var after = Copy(stored);
            change(after);
            if (_invoices.TryUpdate(key, after, stored))
                return stored;
        }

        return null;
    }

    /// <summary>
    /// Puts back an invoice <see cref="VoidOpen"/> or <see cref="Change"/> wrote in a unit that then failed. It bypasses the
    /// Void guard because that write never became the stored state.
    /// </summary>
    internal void Restore(Invoice before) => _invoices[(before.TenantId, before.InvoiceId)] = before;

    private static Invoice Copy(Invoice invoice) => new()
    {
        InvoiceId = invoice.InvoiceId,
        TenantId = invoice.TenantId,
        PeriodStart = invoice.PeriodStart,
        PeriodEnd = invoice.PeriodEnd,
        Currency = invoice.Currency,
        LineItems = [.. invoice.LineItems],
        Subtotal = invoice.Subtotal,
        Tax = invoice.Tax,
        Total = invoice.Total,
        Status = invoice.Status,
        GeneratedAt = invoice.GeneratedAt,
        IssuedAt = invoice.IssuedAt,
        PaidAt = invoice.PaidAt,
        PaymentStatus = invoice.PaymentStatus,
        DueDate = invoice.DueDate,
    };
}
