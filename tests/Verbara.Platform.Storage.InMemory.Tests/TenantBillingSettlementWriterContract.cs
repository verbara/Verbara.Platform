using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// tenant-delete-settles-billing task 1.2 (design D1, D3), run against both implementations of
/// <see cref="ITenantBillingSettlementWriter"/>: it closes exactly the open rows of one tenant, reports each as it was,
/// and persists every closure with its audit entry or none of them.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests.</remarks>
public abstract class TenantBillingSettlementWriterContract
{
    private const string VoidedAction = "billing.invoice.voided";
    private const string ClosedAction = "billing.dunning.closed";

    protected static readonly DateTimeOffset ClosedAt = BillingRows.T0.AddDays(20);

    protected abstract IInvoiceStore Invoices { get; }

    protected abstract IDunningStore Dunning { get; }

    protected abstract IAuditStore Audit { get; }

    protected abstract ITenantBillingSettlementWriter NewWriter(Action<AuditEntry>? beforeEntryWritten = null);

    /// <summary>One tenant's billing: four entries to write when it is settled (one record, then three invoices).</summary>
    protected sealed record SeededBilling(TenantId Tenant, IReadOnlyList<Invoice> Invoices, IReadOnlyList<DunningRecord> Records);

    protected const int EntriesPerSettlement = 4;

    protected async Task<SeededBilling> SeedAsync()
    {
        var tenant = BillingRows.NewTenant();
        Invoice[] invoices =
        [
            BillingRows.Invoice(tenant, InvoiceStatus.Draft),
            BillingRows.Invoice(tenant, InvoiceStatus.Issued, PaymentStatus.Overdue, dueDate: BillingRows.T0.AddDays(15)),
            // Issued and Current: a closer keyed on the payment status instead of the status would miss it.
            BillingRows.Invoice(tenant, InvoiceStatus.Issued, PaymentStatus.Current, dueDate: BillingRows.T0.AddDays(40)),
            BillingRows.Invoice(tenant, InvoiceStatus.Paid),
            BillingRows.Invoice(tenant, InvoiceStatus.Void, PaymentStatus.Overdue),
        ];
        DunningRecord[] records =
        [
            BillingRows.Record(tenant, invoices[1].InvoiceId, TenantStatus.Suspended),
            BillingRows.Record(tenant, invoices[3].InvoiceId, TenantStatus.Warning, isActive: false, resolvedAt: BillingRows.T0.AddDays(5)),
        ];
        foreach (var invoice in invoices)
            await Invoices.SaveAsync(invoice, default);
        foreach (var record in records)
            await Dunning.UpsertAsync(record, default);
        return new SeededBilling(tenant, invoices, records);
    }

    protected static AuditEntry Entry(TenantId tenant, string action, string target, string before, EntityId? entryId = null)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["before"] = before };
        return new AuditEntry
        {
            EntryId = entryId ?? EntityId.New(),
            TenantId = tenant,
            Action = action,
            Category = "billing",
            Severity = "warning",
            ActorId = "u-admin",
            ActorType = "user",
            TargetId = target,
            TargetType = "invoice",
            Metadata = metadata,
            OccurredAt = ClosedAt,
            IntegrityHash = DefaultAuditService.ComputeIntegrityHashV2(
                tenant, "user", "u-admin", action, "invoice", target, ClosedAt, null, metadata),
        };
    }

    protected static AuditEntry DunningEntry(TenantId tenant, ClosedDunningRecord closed) =>
        Entry(tenant, ClosedAction, closed.InvoiceId, closed.CurrentStage.ToString());

    protected static AuditEntry InvoiceEntry(TenantId tenant, VoidedInvoice voided, EntityId? entryId = null) =>
        Entry(tenant, VoidedAction, voided.InvoiceId.Value, $"{voided.PreviousStatus}/{voided.PreviousPaymentStatus}", entryId);

    protected static Task SettleAsync(
        ITenantBillingSettlementWriter writer, TenantId tenant, bool writeOff = true, DateTimeOffset? at = null, CancellationToken ct = default) =>
        writer.SettleAsync(tenant, writeOff, at ?? ClosedAt, r => DunningEntry(tenant, r), i => InvoiceEntry(tenant, i), ct);

    protected async Task<IReadOnlyList<AuditEntry>> TrailAsync(TenantId tenant) =>
        (await Audit.SearchAsync(tenant, new AuditQuery(), default)).Items;

    protected async Task ShouldHoldAsync(TenantId tenant, IEnumerable<Invoice> invoices, IEnumerable<DunningRecord> records)
    {
        (await Invoices.ListAsync(tenant, 1, 50, default)).Should().BeEquivalentTo(invoices);
        foreach (var record in records)
            (await Dunning.GetByInvoiceAsync(record.InvoiceId, default)).Should().BeEquivalentTo(record);
    }

    protected async Task ShouldBeUntouchedAsync(SeededBilling billing)
    {
        await ShouldHoldAsync(billing.Tenant, billing.Invoices, billing.Records);
        (await TrailAsync(billing.Tenant)).Should().BeEmpty("no closure persisted, so no entry did");
    }

    /// <summary>The rows as a settlement leaves them, built from the seed and not from what the store returns.</summary>
    protected async Task ShouldBeSettledAsync(SeededBilling billing, bool writeOff = true)
    {
        var invoices = billing.Invoices.Select(i => Changed(i, i.Status switch
        {
            InvoiceStatus.Issued when writeOff => PaymentStatus.WrittenOff,
            _ => i.PaymentStatus,
        }));
        var records = billing.Records.Select(r => r.IsActive
            ? BillingRows.Record(
                billing.Tenant, EntityId.From(r.InvoiceId), r.CurrentStage, isActive: false, resolvedAt: ClosedAt, id: r.DunningId)
            : r);
        await ShouldHoldAsync(billing.Tenant, invoices, records);

        var trail = await TrailAsync(billing.Tenant);
        trail.Select(e => (e.Action, e.TargetId, Before: e.Metadata!["before"])).Should().BeEquivalentTo(new[]
        {
            (ClosedAction, billing.Records[0].InvoiceId, "Suspended"),
            (VoidedAction, billing.Invoices[0].InvoiceId.Value, "Draft/Current"),
            (VoidedAction, billing.Invoices[1].InvoiceId.Value, "Issued/Overdue"),
            (VoidedAction, billing.Invoices[2].InvoiceId.Value, "Issued/Current"),
        });
        trail.Should().OnlyContain(e => DefaultAuditService.VerifyIntegrity(e));
    }

    private static Invoice Changed(Invoice i, PaymentStatus payment) => new()
    {
        InvoiceId = i.InvoiceId,
        TenantId = i.TenantId,
        PeriodStart = i.PeriodStart,
        PeriodEnd = i.PeriodEnd,
        Currency = i.Currency,
        LineItems = i.LineItems,
        Subtotal = i.Subtotal,
        Tax = i.Tax,
        Total = i.Total,
        Status = i.Status is InvoiceStatus.Draft or InvoiceStatus.Issued ? InvoiceStatus.Void : i.Status,
        GeneratedAt = i.GeneratedAt,
        IssuedAt = i.IssuedAt,
        PaidAt = i.PaidAt,
        PaymentStatus = payment,
        DueDate = i.DueDate,
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettleAsync_ShouldCloseOnlyTheTenantsOpenRowsWithOneEntryEach_WhenItHasOpenAndClosedRows(bool writeOff)
    {
        var billing = await SeedAsync();
        var bystander = await SeedAsync();
        var closed = new List<ClosedDunningRecord>();
        var voided = new List<VoidedInvoice>();

        await NewWriter().SettleAsync(
            billing.Tenant,
            writeOff,
            ClosedAt,
            r => { closed.Add(r); return DunningEntry(billing.Tenant, r); },
            i => { voided.Add(i); return InvoiceEntry(billing.Tenant, i); },
            default);

        await ShouldBeSettledAsync(billing, writeOff);
        await ShouldBeUntouchedAsync(bystander);
        closed.Should().Equal(new ClosedDunningRecord(
            billing.Records[0].DunningId, billing.Records[0].InvoiceId, TenantStatus.Suspended));
        voided.Should().BeEquivalentTo(new[]
        {
            new VoidedInvoice(billing.Invoices[0].InvoiceId, InvoiceStatus.Draft, PaymentStatus.Current, PaymentStatus.Current),
            new VoidedInvoice(billing.Invoices[1].InvoiceId, InvoiceStatus.Issued, PaymentStatus.Overdue,
                writeOff ? PaymentStatus.WrittenOff : PaymentStatus.Overdue),
            new VoidedInvoice(billing.Invoices[2].InvoiceId, InvoiceStatus.Issued, PaymentStatus.Current,
                writeOff ? PaymentStatus.WrittenOff : PaymentStatus.Current),
        });
    }

    [Fact]
    public async Task SettleAsync_ShouldChangeNothingAndWriteNoEntry_WhenTheTenantIsAlreadySettled()
    {
        var billing = await SeedAsync();
        await SettleAsync(NewWriter(), billing.Tenant);

        await SettleAsync(NewWriter(), billing.Tenant, at: ClosedAt.AddDays(1));

        await ShouldBeSettledAsync(billing);
    }

    // The pay route finds an invoice through its record, so a closed one must still be found (design D5).
    [Fact]
    public async Task GetByInvoiceAsync_ShouldFindTheRecord_WhenTheSettlementClosedIt()
    {
        var tenant = BillingRows.NewTenant();
        var invoice = BillingRows.Invoice(tenant, InvoiceStatus.Issued, PaymentStatus.Overdue);
        var record = BillingRows.Record(tenant, invoice.InvoiceId);
        await Invoices.SaveAsync(invoice, default);
        await Dunning.UpsertAsync(record, default);

        await SettleAsync(NewWriter(), tenant);

        (await Dunning.GetActiveAsync(tenant.Value, default)).Should().BeNull("the settlement closed it");
        (await Dunning.GetByInvoiceAsync(record.InvoiceId, default)).Should().BeEquivalentTo(BillingRows.Record(
            tenant, invoice.InvoiceId, isActive: false, resolvedAt: ClosedAt, id: record.DunningId));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(EntriesPerSettlement, true)]
    [InlineData(EntriesPerSettlement, false)]
    public async Task SettleAsync_ShouldPersistNothingThenSettleOnRetry_WhenAnEntryCannotBeWritten(int failing, bool writeOff)
    {
        var billing = await SeedAsync();
        var written = 0;
        var writer = NewWriter(_ =>
        {
            if (++written == failing)
                throw new IOException("the audit store is down");
        });

        var act = () => SettleAsync(writer, billing.Tenant, writeOff);

        await act.Should().ThrowAsync<IOException>();
        await ShouldBeUntouchedAsync(billing);

        await SettleAsync(writer, billing.Tenant, writeOff);
        await ShouldBeSettledAsync(billing, writeOff);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettleAsync_ShouldPersistNothing_WhenACallbackThrows(bool dunningCallback)
    {
        var billing = await SeedAsync();

        var act = () => NewWriter().SettleAsync(
            billing.Tenant,
            true,
            ClosedAt,
            r => dunningCallback ? throw new IOException("no entry") : DunningEntry(billing.Tenant, r),
            _ => throw new IOException("no entry"),
            default);

        await act.Should().ThrowAsync<IOException>();
        await ShouldBeUntouchedAsync(billing);
    }

    [Fact]
    public async Task SettleAsync_ShouldPersistNothing_WhenTheCallIsCancelledBeforeAnEntryIsWritten()
    {
        var billing = await SeedAsync();
        using var cancel = new CancellationTokenSource();
        var writer = NewWriter(_ => cancel.Cancel());

        var act = () => SettleAsync(writer, billing.Tenant, ct: cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await ShouldBeUntouchedAsync(billing);
    }
}
