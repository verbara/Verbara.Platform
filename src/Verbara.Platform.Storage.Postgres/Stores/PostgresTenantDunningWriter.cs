using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Stores;

/// <summary>
/// Postgres <see cref="ITenantDunningWriter"/>: one READ COMMITTED transaction per unit on the data source the tenant,
/// invoice and dunning stores share. It takes the tenant's row first, then reads, so it reads what the unit before it
/// committed; then it writes the record, the invoice and the status, in that order. A return without a commit, a failure or
/// a cancellation rolls everything back when the transaction is disposed. With no tenant stored there is no row to hold, so
/// an opening and a move stop there.
/// </summary>
internal sealed class PostgresTenantDunningWriter : ITenantDunningWriter
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly Func<Task>? _beforeRecordWritten;
    private readonly Func<Task>? _beforeStatusWritten;

    public PostgresTenantDunningWriter(NpgsqlDataSource dataSource)
        : this(dataSource, beforeRecordWritten: null, beforeStatusWritten: null)
    {
    }

    /// <summary>
    /// For tests: <paramref name="beforeRecordWritten"/> runs when the unit has read and before its first write,
    /// <paramref name="beforeStatusWritten"/> when only the status is left, also when the unit will not change it.
    /// </summary>
    internal PostgresTenantDunningWriter(
        NpgsqlDataSource dataSource, Func<Task>? beforeRecordWritten, Func<Task>? beforeStatusWritten)
    {
        _dataSource = dataSource;
        _beforeRecordWritten = beforeRecordWritten;
        _beforeStatusWritten = beforeStatusWritten;
    }

    public async Task<DunningWriteResult> OpenAsync(DunningRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var stored = await PostgresTenantStore.LockForDunningAsync(conn, tx, record.TenantId, ct).ConfigureAwait(false);
        if (stored is null)
            return new DunningWriteResult(DunningWriteOutcome.TenantUnknown, null, null);
        if (stored == TenantStatus.Deleted)
            return new DunningWriteResult(DunningWriteOutcome.TenantDeleted, stored, stored);

        var open = await PostgresDunningStore.ListActiveAsync(conn, tx, record.TenantId, ct).ConfigureAwait(false);
        if (await HasRecordAsync(conn, tx, record.InvoiceId, ct).ConfigureAwait(false))
            return new DunningWriteResult(DunningWriteOutcome.NotDue, stored, stored);

        await RunAsync(_beforeRecordWritten).ConfigureAwait(false);
        record.IsPaused = DunningTenantStatus.OpensPaused(open);
        await WriteRecordAsync(conn, tx, record, ct).ConfigureAwait(false);
        // The update itself checks that the invoice is still Issued; if not, the record goes with the rollback.
        if (await SetPaymentStatusAsync(conn, tx, record.TenantId, record.InvoiceId, PaymentStatus.Overdue, ct).ConfigureAwait(false) == 0)
            return new DunningWriteResult(DunningWriteOutcome.NotDue, stored, stored);

        var before = StagesOf(open);
        var after = await WriteStatusAsync(
            conn, tx, record.TenantId, stored.Value, before, [.. before, record.CurrentStage], ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new DunningWriteResult(DunningWriteOutcome.Applied, stored, after);
    }

    public async Task<DunningWriteResult> MoveStageAsync(
        TenantId tenantId,
        string dunningId,
        TenantStatus fromStage,
        TenantStatus toStage,
        PaymentStatus? payment,
        DateTimeOffset at,
        CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var stored = await PostgresTenantStore.LockForDunningAsync(conn, tx, tenantId.Value, ct).ConfigureAwait(false);
        if (stored is null)
            return new DunningWriteResult(DunningWriteOutcome.TenantUnknown, null, null);
        if (stored == TenantStatus.Deleted)
            return new DunningWriteResult(DunningWriteOutcome.TenantDeleted, stored, stored);

        var open = await PostgresDunningStore.ListActiveAsync(conn, tx, tenantId.Value, ct).ConfigureAwait(false);
        var before = StagesOf(open);
        var record = open.Find(r => r.DunningId == dunningId);
        if (record is null || record.IsPaused || record.CurrentStage != fromStage)
            return new DunningWriteResult(DunningWriteOutcome.NotDue, stored, stored);

        await RunAsync(_beforeRecordWritten).ConfigureAwait(false);
        record.CurrentStage = toStage;
        record.EscalatedAt = at;
        // No row: a payment that found no tenant, and so held no lock, closed the record after it was read here.
        if (await WriteRecordAsync(conn, tx, record, ct).ConfigureAwait(false) == 0)
            return new DunningWriteResult(DunningWriteOutcome.NotDue, stored, stored);
        if (payment is { } paymentStatus)
            await SetPaymentStatusAsync(conn, tx, tenantId.Value, record.InvoiceId, paymentStatus, ct).ConfigureAwait(false);

        var after = await WriteStatusAsync(
            conn, tx, tenantId.Value, stored.Value, before, StagesOf(open), ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new DunningWriteResult(DunningWriteOutcome.Applied, stored, after);
    }

    public async Task<DunningPaymentResult> PayAsync(
        TenantId tenantId, EntityId invoiceId, DateTimeOffset paidAt, bool isPartnerCustomer, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var stored = await PostgresTenantStore.LockForDunningAsync(conn, tx, tenantId.Value, ct).ConfigureAwait(false);
        if (stored == TenantStatus.Deleted)
            return new DunningPaymentResult(DunningWriteOutcome.TenantDeleted, stored, stored, null, null);

        var open = await PostgresDunningStore.ListActiveAsync(conn, tx, tenantId.Value, ct).ConfigureAwait(false);
        if (await ReadInvoiceAsync(conn, tx, tenantId, invoiceId, ct).ConfigureAwait(false) is not { } invoice)
            return new DunningPaymentResult(DunningWriteOutcome.NotDue, stored, stored, null, null);

        await RunAsync(_beforeRecordWritten).ConfigureAwait(false);
        var before = StagesOf(open);
        var paid = open.FindAll(r => r.InvoiceId == invoiceId.Value);
        foreach (var record in paid)
        {
            record.IsActive = false;
            record.ResolvedAt = paidAt;
            await WriteRecordAsync(conn, tx, record, ct).ConfigureAwait(false);
        }

        await conn.ExecuteAsync(
            PostgresInvoiceStore.PaySql,
            p =>
            {
                p.Add(new NpgsqlParameter("TenantId", tenantId.Value));
                p.Add(new NpgsqlParameter("InvoiceId", invoiceId.Value));
                p.Add(new NpgsqlParameter("PaidAt", NpgsqlDbType.TimestampTz) { Value = paidAt.UtcDateTime });
            },
            tx,
            ct).ConfigureAwait(false);

        TenantStatus? after = null;
        if (stored is { } status)
        {
            // Of a Partner's Customer no other record counts, so closing one leaves nothing overdue.
            var left = isPartnerCustomer && paid.Count > 0 ? [] : StagesOf(open.FindAll(r => r.IsActive));
            after = await WriteStatusAsync(conn, tx, tenantId.Value, status, before, left, ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new DunningPaymentResult(DunningWriteOutcome.Applied, stored, after, invoice.Status, invoice.Payment);
    }

    private static TenantStatus[] StagesOf(List<DunningRecord> records) => [.. records.Select(r => r.CurrentStage)];

    private static Task RunAsync(Func<Task>? hook) => hook?.Invoke() ?? Task.CompletedTask;

    // Open or closed: an invoice enters dunning once.
    private static async Task<bool> HasRecordAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string invoiceId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM dunning_records WHERE invoice_id = @InvoiceId)", conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter("InvoiceId", invoiceId));
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private static async Task<(InvoiceStatus Status, PaymentStatus Payment)?> ReadInvoiceAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TenantId tenantId, EntityId invoiceId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT status, payment_status FROM invoices WHERE tenant_id = @TenantId AND invoice_id = @InvoiceId", conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", tenantId.Value));
        cmd.Parameters.Add(new NpgsqlParameter("InvoiceId", invoiceId.Value));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? ((InvoiceStatus)reader.GetInt16("status"), (PaymentStatus)reader.GetInt16("payment_status"))
            : null;
    }

    private static Task<int> WriteRecordAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, DunningRecord record, CancellationToken ct) =>
        conn.ExecuteAsync(PostgresDunningStore.UpsertSql, p => PostgresDunningStore.AddUpsertParameters(p, record), tx, ct);

    private static Task<int> SetPaymentStatusAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, string invoiceId, PaymentStatus payment, CancellationToken ct) =>
        conn.ExecuteAsync(
            PostgresInvoiceStore.SetPaymentStatusSql,
            p =>
            {
                p.Add(new NpgsqlParameter("TenantId", tenantId));
                p.Add(new NpgsqlParameter("InvoiceId", invoiceId));
                p.Add(new NpgsqlParameter("PaymentStatus", (short)payment));
            },
            tx,
            ct);

    /// <summary>Writes the status the rule decides, if any, and returns the one that is stored then.</summary>
    private async Task<TenantStatus> WriteStatusAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string tenantId,
        TenantStatus stored,
        IReadOnlyCollection<TenantStatus> openBefore,
        IReadOnlyCollection<TenantStatus> openAfter,
        CancellationToken ct)
    {
        await RunAsync(_beforeStatusWritten).ConfigureAwait(false);
        if (DunningTenantStatus.Decide(stored, openBefore, openAfter) is not { } status)
            return stored;

        await conn.ExecuteAsync(
            PostgresTenantStore.UpdateStatusSql,
            p => PostgresTenantStore.AddUpdateStatusParameters(p, tenantId, status),
            tx,
            ct).ConfigureAwait(false);
        return status;
    }
}
