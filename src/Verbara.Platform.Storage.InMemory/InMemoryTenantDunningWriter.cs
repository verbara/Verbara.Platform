using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.InMemory;

/// <summary>
/// Dev/test mirror of <c>PostgresTenantDunningWriter</c>. A unit holds <see cref="InMemoryDunningStore.Gate"/> and writes the
/// status last, through <see cref="ITenantStore"/>, so a failure puts back only the record and the invoice. A tenant route
/// does not take the gate: a status it writes can land in the middle of a unit, which Postgres does not allow.
/// </summary>
internal sealed class InMemoryTenantDunningWriter : ITenantDunningWriter
{
    private readonly InMemoryInvoiceStore _invoices;
    private readonly InMemoryDunningStore _dunning;
    private readonly ITenantStore _tenants;
    private readonly Func<Task>? _beforeRecordWritten;
    private readonly Func<Task>? _beforeStatusWritten;

    public InMemoryTenantDunningWriter(InMemoryInvoiceStore invoices, InMemoryDunningStore dunning, ITenantStore tenants)
        : this(invoices, dunning, tenants, beforeRecordWritten: null, beforeStatusWritten: null)
    {
    }

    /// <summary>
    /// For tests: <paramref name="beforeRecordWritten"/> runs when the unit has read and before its first write,
    /// <paramref name="beforeStatusWritten"/> when only the status is left, also when the unit will not change it.
    /// </summary>
    internal InMemoryTenantDunningWriter(
        InMemoryInvoiceStore invoices,
        InMemoryDunningStore dunning,
        ITenantStore tenants,
        Func<Task>? beforeRecordWritten,
        Func<Task>? beforeStatusWritten)
    {
        _invoices = invoices;
        _dunning = dunning;
        _tenants = tenants;
        _beforeRecordWritten = beforeRecordWritten;
        _beforeStatusWritten = beforeStatusWritten;
    }

    public Task<DunningWriteResult> OpenAsync(DunningRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        return RunAsync(record.TenantId, UnitAsync, ct);

        async Task<DunningWriteResult> UnitAsync(TenantStatus? stored, Stack<Action> undo)
        {
            if (stored is null)
                return new DunningWriteResult(DunningWriteOutcome.TenantUnknown, null, null);
            if (stored == TenantStatus.Deleted)
                return new DunningWriteResult(DunningWriteOutcome.TenantDeleted, stored, stored);

            var open = _dunning.ListActive(record.TenantId);
            if (await _dunning.GetByInvoiceAsync(record.InvoiceId, ct).ConfigureAwait(false) is not null)
                return new DunningWriteResult(DunningWriteOutcome.NotDue, stored, stored);

            await RunHookAsync(_beforeRecordWritten, ct).ConfigureAwait(false);
            if (SetPaymentStatus(record.TenantId, record.InvoiceId, PaymentStatus.Overdue, undo) is null)
                return new DunningWriteResult(DunningWriteOutcome.NotDue, stored, stored);
            record.IsPaused = DunningTenantStatus.OpensPaused(open);
            await _dunning.UpsertAsync(record, ct).ConfigureAwait(false);
            undo.Push(() => _dunning.Remove(record.DunningId));

            var before = StagesOf(open);
            var after = await WriteStatusAsync(
                record.TenantId, stored.Value, before, [.. before, record.CurrentStage], ct).ConfigureAwait(false);
            return new DunningWriteResult(DunningWriteOutcome.Applied, stored, after);
        }
    }

    public Task<DunningWriteResult> MoveStageAsync(
        TenantId tenantId,
        string dunningId,
        TenantStatus fromStage,
        TenantStatus toStage,
        PaymentStatus? payment,
        DateTimeOffset at,
        CancellationToken ct)
    {
        return RunAsync(tenantId.Value, UnitAsync, ct);

        async Task<DunningWriteResult> UnitAsync(TenantStatus? stored, Stack<Action> undo)
        {
            if (stored is null)
                return new DunningWriteResult(DunningWriteOutcome.TenantUnknown, null, null);
            if (stored == TenantStatus.Deleted)
                return new DunningWriteResult(DunningWriteOutcome.TenantDeleted, stored, stored);

            var open = _dunning.ListActive(tenantId.Value);
            var before = StagesOf(open);
            var record = open.FirstOrDefault(r => r.DunningId == dunningId);
            if (record is null || record.IsPaused || record.CurrentStage != fromStage)
                return new DunningWriteResult(DunningWriteOutcome.NotDue, stored, stored);

            await RunHookAsync(_beforeRecordWritten, ct).ConfigureAwait(false);
            record.CurrentStage = toStage;
            var written = _dunning.ChangeActive(dunningId, r =>
            {
                r.CurrentStage = toStage;
                r.EscalatedAt = at;
            });
            if (written is null)
                return new DunningWriteResult(DunningWriteOutcome.NotDue, stored, stored);
            undo.Push(() => _dunning.Restore(written));
            if (payment is { } paymentStatus)
                SetPaymentStatus(tenantId.Value, record.InvoiceId, paymentStatus, undo);

            var after = await WriteStatusAsync(tenantId.Value, stored.Value, before, StagesOf(open), ct).ConfigureAwait(false);
            return new DunningWriteResult(DunningWriteOutcome.Applied, stored, after);
        }
    }

    public Task<DunningPaymentResult> PayAsync(
        TenantId tenantId, EntityId invoiceId, DateTimeOffset paidAt, bool isPartnerCustomer, CancellationToken ct)
    {
        return RunAsync(tenantId.Value, UnitAsync, ct);

        async Task<DunningPaymentResult> UnitAsync(TenantStatus? stored, Stack<Action> undo)
        {
            if (stored == TenantStatus.Deleted)
                return new DunningPaymentResult(DunningWriteOutcome.TenantDeleted, stored, stored, null, null);

            var open = _dunning.ListActive(tenantId.Value);
            if (await _invoices.GetByIdAsync(tenantId, invoiceId, ct).ConfigureAwait(false) is not { } invoice)
                return new DunningPaymentResult(DunningWriteOutcome.NotDue, stored, stored, null, null);

            await RunHookAsync(_beforeRecordWritten, ct).ConfigureAwait(false);
            var paid = open.Where(r => r.InvoiceId == invoiceId.Value).ToList();
            foreach (var record in paid)
                Close(record.DunningId);

            var unpaid = _invoices.Change(tenantId, invoiceId, i => i.Status != InvoiceStatus.Void, i =>
            {
                i.Status = InvoiceStatus.Paid;
                i.PaymentStatus = PaymentStatus.Current;
                i.PaidAt = paidAt;
            });
            if (unpaid is not null)
                undo.Push(() => _invoices.Restore(unpaid));

            TenantStatus? after = null;
            if (stored is { } status)
            {
                // Of a Partner's Customer no other record counts, so closing one leaves nothing overdue.
                var left = isPartnerCustomer && paid.Count > 0 ? [] : StagesOf(open.Except(paid));
                after = await WriteStatusAsync(tenantId.Value, status, StagesOf(open), left, ct).ConfigureAwait(false);
            }

            return new DunningPaymentResult(DunningWriteOutcome.Applied, stored, after, invoice.Status, invoice.PaymentStatus);

            void Close(string dunningId)
            {
                var closed = _dunning.ChangeActive(dunningId, r =>
                {
                    r.IsActive = false;
                    r.ResolvedAt = paidAt;
                });
                if (closed is not null)
                    undo.Push(() => _dunning.Restore(closed));
            }
        }
    }

    // Runs one unit under the gate with the tenant's status, and takes back what it wrote when it fails.
    private async Task<T> RunAsync<T>(string tenantId, Func<TenantStatus?, Stack<Action>, Task<T>> unit, CancellationToken ct)
    {
        await _dunning.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var undo = new Stack<Action>();
            try
            {
                var stored = (await _tenants.GetAsync(tenantId, ct).ConfigureAwait(false))?.Status;
                return await unit(stored, undo).ConfigureAwait(false);
            }
            catch
            {
                while (undo.TryPop(out var step))
                    step();
                throw;
            }
        }
        finally
        {
            _dunning.Gate.Release();
        }
    }

    private static TenantStatus[] StagesOf(IEnumerable<DunningRecord> records) => [.. records.Select(r => r.CurrentStage)];

    private static async Task RunHookAsync(Func<Task>? hook, CancellationToken ct)
    {
        if (hook is not null)
            await hook().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    // Only while the invoice is Issued, as PostgresInvoiceStore.SetPaymentStatusSql.
    private Invoice? SetPaymentStatus(string tenantId, string invoiceId, PaymentStatus payment, Stack<Action> undo)
    {
        var before = _invoices.Change(
            new TenantId(tenantId), EntityId.From(invoiceId), i => i.Status == InvoiceStatus.Issued, i => i.PaymentStatus = payment);
        if (before is not null)
            undo.Push(() => _invoices.Restore(before));
        return before;
    }

    // Writes the status the rule decides, if any, and returns the one that is stored then.
    private async Task<TenantStatus> WriteStatusAsync(
        string tenantId, TenantStatus stored, TenantStatus[] openBefore, TenantStatus[] openAfter, CancellationToken ct)
    {
        await RunHookAsync(_beforeStatusWritten, ct).ConfigureAwait(false);
        if (DunningTenantStatus.Decide(stored, openBefore, openAfter) is not { } status)
            return stored;
        await _tenants.UpdateStatusAsync(tenantId, status, ct).ConfigureAwait(false);
        return status;
    }
}
