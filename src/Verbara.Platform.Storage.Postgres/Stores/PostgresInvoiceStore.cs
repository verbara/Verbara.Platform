using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Data.Npgsql;

namespace Verbara.Platform.Storage.Postgres.Stores;

public sealed class PostgresInvoiceStore : IInvoiceStore
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresInvoiceStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    // Run by PostgresTenantBillingSettlementWriter inside its transaction. Draft (0) and Issued (1) become Void (3); an
    // Issued invoice becomes WrittenOff (3) when @WriteOff. The CTE is there because RETURNING alone gives only new
    // values before PostgreSQL 18.
    internal const string VoidOpenSql =
        "WITH candidates AS (SELECT invoice_id, status, payment_status FROM invoices " +
        "WHERE tenant_id = @TenantId AND status IN (0, 1) ORDER BY invoice_id FOR UPDATE) " +
        "UPDATE invoices i SET status = 3, " +
        "payment_status = CASE WHEN c.status = 1 AND @WriteOff THEN 3 ELSE c.payment_status END " +
        "FROM candidates c WHERE i.invoice_id = c.invoice_id " +
        "RETURNING i.invoice_id, c.status AS previous_status, c.payment_status AS previous_payment_status, i.payment_status";

    // The next two are run by PostgresTenantDunningWriter inside its transaction. Each names only the columns it changes, so
    // it writes nothing back from an earlier read: a stage's payment status only while the invoice is Issued (1), and a
    // payment (2 = Paid, 0 = Current) on anything but a Void (3) invoice.
    internal const string SetPaymentStatusSql =
        "UPDATE invoices SET payment_status = @PaymentStatus WHERE tenant_id = @TenantId AND invoice_id = @InvoiceId AND status = 1";

    internal const string PaySql =
        "UPDATE invoices SET status = 2, payment_status = 0, paid_at = @PaidAt " +
        "WHERE tenant_id = @TenantId AND invoice_id = @InvoiceId AND status <> 3";

    public async Task SaveAsync(Invoice invoice, CancellationToken ct)
    {
        var lineItemsJson = JsonSerializer.Serialize(invoice.LineItems, PostgresJson.Ctx.IReadOnlyListInvoiceLineItem);

        // status 3 = Void: a voided invoice stays as it is, whatever an earlier read of it is saved with.
        await _dataSource.ExecuteAsync(
            "INSERT INTO invoices (invoice_id, tenant_id, period_start, period_end, currency, line_items, subtotal, tax, total, status, generated_at, issued_at, paid_at, due_date, payment_status) " +
            "VALUES (@InvoiceId, @TenantId, @PeriodStart, @PeriodEnd, @Currency, @LineItems::jsonb, @Subtotal, @Tax, @Total, @Status, @GeneratedAt, @IssuedAt, @PaidAt, @DueDate, @PaymentStatus) " +
            "ON CONFLICT (invoice_id) DO UPDATE SET " +
            "tenant_id = EXCLUDED.tenant_id, period_start = EXCLUDED.period_start, period_end = EXCLUDED.period_end, " +
            "currency = EXCLUDED.currency, line_items = EXCLUDED.line_items, subtotal = EXCLUDED.subtotal, " +
            "tax = EXCLUDED.tax, total = EXCLUDED.total, status = EXCLUDED.status, generated_at = EXCLUDED.generated_at, " +
            "issued_at = EXCLUDED.issued_at, paid_at = EXCLUDED.paid_at, due_date = EXCLUDED.due_date, payment_status = EXCLUDED.payment_status " +
            "WHERE invoices.status <> 3",
            p =>
            {
                p.Add(new NpgsqlParameter("InvoiceId",   invoice.InvoiceId.Value));
                p.Add(new NpgsqlParameter("TenantId",    invoice.TenantId.Value));
                p.Add(new NpgsqlParameter("PeriodStart", invoice.PeriodStart));
                p.Add(new NpgsqlParameter("PeriodEnd",   invoice.PeriodEnd));
                p.Add(new NpgsqlParameter("Currency",    invoice.Currency));
                p.Add(new NpgsqlParameter("LineItems",   lineItemsJson));
                p.Add(new NpgsqlParameter("Subtotal",    invoice.Subtotal));
                p.Add(new NpgsqlParameter("Tax",         invoice.Tax));
                p.Add(new NpgsqlParameter("Total",       invoice.Total));
                p.Add(new NpgsqlParameter("Status",      (short)invoice.Status));
                p.Add(new NpgsqlParameter("GeneratedAt", invoice.GeneratedAt));
                p.Add(new NpgsqlParameter("IssuedAt", NpgsqlDbType.TimestampTz) { Value = (object?)invoice.IssuedAt ?? DBNull.Value });
                p.Add(new NpgsqlParameter("PaidAt", NpgsqlDbType.TimestampTz) { Value = (object?)invoice.PaidAt ?? DBNull.Value });
                p.Add(new NpgsqlParameter("DueDate", NpgsqlDbType.TimestampTz) { Value = (object?)invoice.DueDate ?? DBNull.Value });
                p.Add(new NpgsqlParameter("PaymentStatus", (short)invoice.PaymentStatus));
            },
            ct);
    }

    public async Task<Invoice?> GetByIdAsync(TenantId tenantId, EntityId invoiceId, CancellationToken ct)
    {
        var row = await _dataSource.QuerySingleOrDefaultAsync(
            "SELECT invoice_id, tenant_id, period_start, period_end, currency, line_items, subtotal, tax, total, status, generated_at, issued_at, paid_at, due_date, payment_status " +
            "FROM invoices WHERE tenant_id = @TenantId AND invoice_id = @InvoiceId",
            p => { p.Add(new NpgsqlParameter("TenantId", tenantId.Value)); p.Add(new NpgsqlParameter("InvoiceId", invoiceId.Value)); },
            InvoiceRow.Map, ct);

        return row?.ToInvoice();
    }

    public async Task<IReadOnlyList<Invoice>> ListAsync(TenantId tenantId, int page, int pageSize, CancellationToken ct)
    {
        var rows = await _dataSource.QueryListAsync(
            "SELECT invoice_id, tenant_id, period_start, period_end, currency, line_items, subtotal, tax, total, status, generated_at, issued_at, paid_at, due_date, payment_status " +
            "FROM invoices WHERE tenant_id = @TenantId ORDER BY period_start DESC " +
            "LIMIT @PageSize OFFSET @Offset",
            p => { p.Add(new NpgsqlParameter("TenantId", tenantId.Value)); p.Add(new NpgsqlParameter("PageSize", pageSize)); p.Add(new NpgsqlParameter("Offset", (page - 1) * pageSize)); },
            InvoiceRow.Map, ct);

        return rows.Select(r => r.ToInvoice()).ToList();
    }

    public async Task UpdateStatusAsync(TenantId tenantId, EntityId invoiceId, InvoiceStatus status, CancellationToken ct)
    {
        await _dataSource.ExecuteAsync(
            "UPDATE invoices SET status = @Status, " +
            "issued_at = CASE WHEN @Status = 1 THEN NOW() ELSE issued_at END, " +
            "paid_at = CASE WHEN @Status = 2 THEN NOW() ELSE paid_at END " +
            "WHERE tenant_id = @TenantId AND invoice_id = @InvoiceId AND status <> 3",
            p =>
            {
                p.Add(new NpgsqlParameter("TenantId",  tenantId.Value));
                p.Add(new NpgsqlParameter("InvoiceId", invoiceId.Value));
                p.Add(new NpgsqlParameter("Status",    (short)status));
            },
            ct);
    }

    public async Task<IReadOnlyList<Invoice>> ListByStatusAsync(InvoiceStatus status, CancellationToken ct = default)
    {
        var rows = await _dataSource.QueryListAsync(
            "SELECT invoice_id, tenant_id, period_start, period_end, currency, line_items, subtotal, tax, total, status, generated_at, issued_at, paid_at, due_date, payment_status " +
            "FROM invoices WHERE status = @Status ORDER BY period_start DESC",
            p => p.Add(new NpgsqlParameter("Status", (short)status)),
            InvoiceRow.Map, ct);

        return rows.Select(r => r.ToInvoice()).ToList();
    }

    private sealed class InvoiceRow
    {
        public string invoice_id { get; init; } = null!;
        public string tenant_id { get; init; } = null!;
        public DateTime period_start { get; init; }
        public DateTime period_end { get; init; }
        public string currency { get; init; } = null!;
        public string line_items { get; init; } = null!;
        public decimal subtotal { get; init; }
        public decimal tax { get; init; }
        public decimal total { get; init; }
        public short status { get; init; }
        public DateTime generated_at { get; init; }
        public DateTime? issued_at { get; init; }
        public DateTime? paid_at { get; init; }
        public DateTime? due_date { get; init; }
        public short payment_status { get; init; }

        public static InvoiceRow Map(NpgsqlDataReader r) => new()
        {
            invoice_id     = r.GetString("invoice_id"),
            tenant_id      = r.GetString("tenant_id"),
            period_start   = r.GetDateTime("period_start"),
            period_end     = r.GetDateTime("period_end"),
            currency       = r.GetString("currency"),
            line_items     = r.GetString("line_items"),
            subtotal       = r.GetDecimal("subtotal"),
            tax            = r.GetDecimal("tax"),
            total          = r.GetDecimal("total"),
            status         = r.GetInt16("status"),
            generated_at   = r.GetDateTime("generated_at"),
            issued_at      = r.GetDateTimeOrNull("issued_at"),
            paid_at        = r.GetDateTimeOrNull("paid_at"),
            due_date       = r.GetDateTimeOrNull("due_date"),
            payment_status = r.GetInt16("payment_status"),
        };

        public Invoice ToInvoice() => new()
        {
            InvoiceId = EntityId.From(invoice_id),
            TenantId = new TenantId(tenant_id),
            PeriodStart = period_start,
            PeriodEnd = period_end,
            Currency = currency,
            LineItems = JsonSerializer.Deserialize(line_items, PostgresJson.Ctx.IReadOnlyListInvoiceLineItem) ?? [],
            Subtotal = subtotal,
            Tax = tax,
            Total = total,
            Status = (InvoiceStatus)status,
            GeneratedAt = generated_at,
            IssuedAt = issued_at,
            PaidAt = paid_at,
            DueDate = due_date,
            PaymentStatus = (PaymentStatus)payment_status,
        };
    }
}
