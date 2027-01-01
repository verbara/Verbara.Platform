using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Stores;

/// <summary>
/// Postgres <see cref="ITenantBillingSettlementWriter"/> (tenant-delete-settles-billing, design D3): the closers of
/// <see cref="PostgresDunningStore"/> and <see cref="PostgresInvoiceStore"/>, each followed by one insert of
/// <see cref="PostgresAuditStore"/> per row it returned, on one connection inside one transaction of the data source the
/// three stores share, after it takes the tenant's row. A failure, a throwing callback or a cancellation before the
/// commit rolls everything back when the transaction is disposed. The precedent is
/// <see cref="PostgresContactAuditWriter"/>.
/// </summary>
internal sealed class PostgresTenantBillingSettlementWriter : ITenantBillingSettlementWriter
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly Action<AuditEntry>? _beforeEntryWritten;

    public PostgresTenantBillingSettlementWriter(NpgsqlDataSource dataSource)
        : this(dataSource, beforeEntryWritten: null)
    {
    }

    /// <summary>For tests: <paramref name="beforeEntryWritten"/> receives each entry before its insert.</summary>
    internal PostgresTenantBillingSettlementWriter(NpgsqlDataSource dataSource, Action<AuditEntry>? beforeEntryWritten)
    {
        _dataSource = dataSource;
        _beforeEntryWritten = beforeEntryWritten;
    }

    public async Task SettleAsync(
        TenantId tenantId,
        bool writeOffIssued,
        DateTimeOffset closedAt,
        Func<ClosedDunningRecord, AuditEntry> dunningEntry,
        Func<VoidedInvoice, AuditEntry> invoiceEntry,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dunningEntry);
        ArgumentNullException.ThrowIfNull(invoiceEntry);

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        // First, as every writer of the tenant's dunning records. What is open is closed also when no tenant is stored.
        await PostgresTenantStore.LockForDunningAsync(conn, tx, tenantId.Value, ct).ConfigureAwait(false);

        foreach (var record in await CloseDunningAsync(conn, tx, tenantId, closedAt, ct).ConfigureAwait(false))
            await InsertEntryAsync(conn, tx, dunningEntry(record), ct).ConfigureAwait(false);
        foreach (var invoice in await VoidInvoicesAsync(conn, tx, tenantId, writeOffIssued, ct).ConfigureAwait(false))
            await InsertEntryAsync(conn, tx, invoiceEntry(invoice), ct).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    // Both closers read their rows to the end before the first insert: a connection runs one command at a time. They use
    // NpgsqlCommand because the NpgsqlExecutor facade offers no query on a connection.
    private static async Task<List<ClosedDunningRecord>> CloseDunningAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TenantId tenantId, DateTimeOffset closedAt, CancellationToken ct)
    {
        var closed = new List<ClosedDunningRecord>();
        await using var cmd = new NpgsqlCommand(PostgresDunningStore.CloseActiveSql, conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = tenantId.Value });
        cmd.Parameters.Add(new NpgsqlParameter("ResolvedAt", NpgsqlDbType.TimestampTz) { Value = closedAt.UtcDateTime });
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var dunningId = reader.GetString("dunning_id");
            // Not Enum.Parse: its ArgumentException would blame the request (400) for a bad stored row.
            if (!Enum.TryParse<TenantStatus>(reader.GetString("current_stage"), out var stage))
                throw new InvalidDataException($"Dunning record '{dunningId}' has an unknown current_stage.");
            closed.Add(new ClosedDunningRecord(dunningId, reader.GetString("invoice_id"), stage));
        }

        return closed;
    }

    private static async Task<List<VoidedInvoice>> VoidInvoicesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, TenantId tenantId, bool writeOffIssued, CancellationToken ct)
    {
        var voided = new List<VoidedInvoice>();
        await using var cmd = new NpgsqlCommand(PostgresInvoiceStore.VoidOpenSql, conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = tenantId.Value });
        cmd.Parameters.Add(new NpgsqlParameter("WriteOff", NpgsqlDbType.Boolean) { Value = writeOffIssued });
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            voided.Add(new VoidedInvoice(
                EntityId.From(reader.GetString("invoice_id")),
                (InvoiceStatus)reader.GetInt16("previous_status"),
                (PaymentStatus)reader.GetInt16("previous_payment_status"),
                (PaymentStatus)reader.GetInt16("payment_status")));
        }

        return voided;
    }

    private async Task InsertEntryAsync(NpgsqlConnection conn, NpgsqlTransaction tx, AuditEntry entry, CancellationToken ct)
    {
        _beforeEntryWritten?.Invoke(entry);
        ct.ThrowIfCancellationRequested();
        await conn.ExecuteAsync(
            PostgresAuditStore.InsertSql, p => PostgresAuditStore.AddInsertParameters(p, entry), tx, ct).ConfigureAwait(false);
    }
}
