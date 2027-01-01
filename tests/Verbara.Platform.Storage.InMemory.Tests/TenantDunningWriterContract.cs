using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// tenant-status-follows-the-worst-overdue-invoice task 2.1 (design D3 to D5, D7), run against both implementations of
/// <see cref="ITenantDunningWriter"/>: each unit writes a record, its invoice and the tenant's status together, decides on
/// what is stored when it runs, and writes nothing when it is refused or fails.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests.</remarks>
public abstract class TenantDunningWriterContract
{
    private static readonly DateTimeOffset At = BillingRows.T0.AddDays(20);

    private readonly TenantId _tenant = BillingRows.NewTenant();

    public enum Unit
    {
        Open,
        Move,
        Pay,
    }

    protected abstract IInvoiceStore Invoices { get; }

    protected abstract IDunningStore Dunning { get; }

    protected abstract ITenantStore Tenants { get; }

    protected abstract ITenantBillingSettlementWriter Settlement { get; }

    /// <summary>The hooks run before the unit's first write, and before the status when all the rest is written.</summary>
    protected abstract ITenantDunningWriter NewWriter(Func<Task>? beforeRecordWritten = null, Func<Task>? beforeStatusWritten = null);

    [Theory]
    [InlineData(TenantStatus.Active, TenantStatus.Warning)]
    [InlineData(TenantStatus.Suspended, TenantStatus.Suspended)] // by hand
    [InlineData(TenantStatus.Warning, TenantStatus.Warning, TenantStatus.Warning)]
    [InlineData(TenantStatus.Suspended, TenantStatus.Suspended, TenantStatus.Suspended)]
    [InlineData(TenantStatus.Active, TenantStatus.Active, TenantStatus.Suspended)] // activated by hand
    [InlineData(TenantStatus.Suspended, TenantStatus.Suspended, TenantStatus.Warning, TenantStatus.Suspended)]
    public async Task OpenAsync_ShouldWriteTheRecordItsInvoiceAndTheWorstStage_WhenTheInvoiceIsOverdue(
        TenantStatus stored, TenantStatus expected, params TenantStatus[] others)
    {
        await SeedTenantAsync(stored);
        var untouched = await SeedOthersAsync(others);
        var invoice = await SeedInvoiceAsync();

        var result = await NewWriter().OpenAsync(NewRecord(invoice), default);

        result.Should().Be(new DunningWriteResult(DunningWriteOutcome.Applied, stored, expected));
        await ShouldHoldAsync(
            expected, [.. untouched, (Row(invoice, payment: PaymentStatus.Overdue), NewRecord(invoice))]);
    }

    [Theory]
    [InlineData(TenantStatus.Warning, TenantStatus.Warning, TenantStatus.Degraded, null, TenantStatus.Degraded)]
    [InlineData(TenantStatus.Degraded, TenantStatus.Degraded, TenantStatus.Suspended, PaymentStatus.Delinquent, TenantStatus.Suspended)]
    [InlineData(TenantStatus.Active, TenantStatus.Suspended, TenantStatus.PendingDeletion, PaymentStatus.WrittenOff, TenantStatus.PendingDeletion)]
    [InlineData(TenantStatus.Suspended, TenantStatus.Warning, TenantStatus.Degraded, null, TenantStatus.Suspended, TenantStatus.Suspended)]
    [InlineData(TenantStatus.Suspended, TenantStatus.Degraded, TenantStatus.Suspended, PaymentStatus.Delinquent, TenantStatus.Suspended, TenantStatus.Suspended, TenantStatus.Warning)]
    [InlineData(TenantStatus.Degraded, TenantStatus.Degraded, TenantStatus.Suspended, PaymentStatus.Delinquent, TenantStatus.Suspended, TenantStatus.Warning, TenantStatus.Degraded)]
    public async Task MoveStageAsync_ShouldWriteTheStageItsInvoiceAndTheWorstStage_WhenTheRecordIsDue(
        TenantStatus stored, TenantStatus from, TenantStatus to, PaymentStatus? payment, TenantStatus expected, params TenantStatus[] others)
    {
        await SeedTenantAsync(stored);
        var untouched = await SeedOthersAsync(others);
        var record = await SeedRecordAsync(from);

        var result = await NewWriter().MoveStageAsync(_tenant, record.DunningId, from, to, payment, At, default);

        result.Should().Be(new DunningWriteResult(DunningWriteOutcome.Applied, stored, expected));
        await ShouldHoldAsync(
            expected,
            [
                .. untouched,
                (Row(EntityId.From(record.InvoiceId), payment: payment ?? PaymentStatus.Overdue), Changed(record, r =>
                {
                    r.CurrentStage = to;
                    r.EscalatedAt = At;
                })),
            ]);
    }

    [Theory]
    [InlineData(TenantStatus.Warning, TenantStatus.Warning, TenantStatus.Active)]
    [InlineData(TenantStatus.Suspended, TenantStatus.Warning, TenantStatus.Active)] // suspended by hand
    [InlineData(TenantStatus.Suspended, TenantStatus.Warning, TenantStatus.Suspended, TenantStatus.Suspended)]
    [InlineData(TenantStatus.Suspended, TenantStatus.Suspended, TenantStatus.Warning, TenantStatus.Warning)]
    [InlineData(TenantStatus.Suspended, TenantStatus.Degraded, TenantStatus.Suspended, TenantStatus.Warning)] // suspended by hand
    [InlineData(TenantStatus.Suspended, TenantStatus.Suspended, TenantStatus.Degraded, TenantStatus.Warning, TenantStatus.Degraded)]
    public async Task PayAsync_ShouldPayTheInvoiceCloseItsRecordAndWriteTheWorstStageLeft_WhenTheRecordIsOpen(
        TenantStatus stored, TenantStatus paid, TenantStatus expected, params TenantStatus[] others)
    {
        await SeedTenantAsync(stored);
        var untouched = await SeedOthersAsync(others);
        var record = await SeedRecordAsync(paid);

        var result = await PayAsync(record);

        result.Should().Be(new DunningPaymentResult(
            DunningWriteOutcome.Applied, stored, expected, InvoiceStatus.Issued, PaymentStatus.Overdue));
        await ShouldHoldAsync(expected, [.. untouched, Paid(record)]);
    }

    [Fact]
    public async Task PayAsync_ShouldCountAPausedRecordAndKeepItsFlag_WhenItIsTheWorstLeftOrTheOnePaid()
    {
        await SeedTenantAsync(TenantStatus.Suspended);
        var worst = await SeedRecordAsync(TenantStatus.Suspended, isPaused: true);
        var lighter = await SeedRecordAsync(TenantStatus.Warning);

        (await PayAsync(lighter)).StatusAfter.Should().Be(TenantStatus.Suspended);
        (await PayAsync(worst)).StatusAfter.Should().Be(TenantStatus.Active);

        await ShouldHoldAsync(TenantStatus.Active, [Paid(lighter), Paid(worst)]);
    }

    [Fact]
    public async Task PayAsync_ShouldChangeNoStatus_WhenTheRecordIsAlreadyClosed()
    {
        await SeedTenantAsync(TenantStatus.Warning);
        var record = await SeedRecordAsync(TenantStatus.Warning);
        await PayAsync(record);
        await Tenants.UpdateStatusAsync(_tenant.Value, TenantStatus.Suspended, default);

        (await PayAsync(record)).Should().Be(new DunningPaymentResult(
            DunningWriteOutcome.Applied, TenantStatus.Suspended, TenantStatus.Suspended, InvoiceStatus.Paid, PaymentStatus.Current));

        await ShouldHoldAsync(TenantStatus.Suspended, [Paid(record)]);
    }

    [Fact]
    public async Task PayAsync_ShouldMakeThePartnersCustomerActiveOnlyWhenItClosesARecord_WhenItStillHasAnother()
    {
        await SeedTenantAsync(TenantStatus.Suspended);
        var untouched = await SeedOthersAsync([TenantStatus.Suspended]);
        var record = await SeedRecordAsync(TenantStatus.Warning);

        (await PayAsync(record, isPartnerCustomer: true)).StatusAfter.Should().Be(TenantStatus.Active);
        await ShouldHoldAsync(TenantStatus.Active, [.. untouched, Paid(record)]);

        await Tenants.UpdateStatusAsync(_tenant.Value, TenantStatus.Suspended, default);
        (await PayAsync(record, isPartnerCustomer: true)).StatusAfter.Should().Be(TenantStatus.Suspended);
        await ShouldHoldAsync(TenantStatus.Suspended, [.. untouched, Paid(record)]);
    }

    [Theory]
    [InlineData(Unit.Open)]
    [InlineData(Unit.Move)]
    [InlineData(Unit.Pay)]
    public async Task Unit_ShouldWriteNothing_WhenTheTenantIsAlreadyDeleted(Unit unit)
    {
        await SeedTenantAsync(TenantStatus.Deleted);
        var (record, invoice, rows) = await SeedForAsync();

        (await RunAsync(NewWriter(), unit, record, invoice)).Should().Be(
            new DunningWriteResult(DunningWriteOutcome.TenantDeleted, TenantStatus.Deleted, TenantStatus.Deleted));

        await ShouldHoldAsync(TenantStatus.Deleted, rows);
    }

    [Theory]
    [InlineData(Unit.Open)]
    [InlineData(Unit.Move)]
    [InlineData(Unit.Pay)]
    public async Task Unit_ShouldWriteNothing_WhenTheTenantWasDeletedAndSettledAfterTheCallerReadIt(Unit unit)
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var (record, invoice, _) = await SeedForAsync();
        await Tenants.UpdateStatusAsync(_tenant.Value, TenantStatus.Deleted, default);
        await BillingRows.SettleAsync(Settlement, _tenant, At);

        (await RunAsync(NewWriter(), unit, record, invoice)).Outcome.Should().Be(DunningWriteOutcome.TenantDeleted);

        await ShouldHoldAsync(
            TenantStatus.Deleted,
            [
                (Voided(EntityId.From(record.InvoiceId)), Closed(record)),
                (Voided(invoice), null),
            ]);
    }

    [Theory]
    [InlineData(Unit.Open)]
    [InlineData(Unit.Move)]
    public async Task Unit_ShouldWriteNothing_WhenNoTenantIsStoredUnderTheId(Unit unit)
    {
        var (record, invoice, rows) = await SeedForAsync();

        (await RunAsync(NewWriter(), unit, record, invoice)).Should().Be(
            new DunningWriteResult(DunningWriteOutcome.TenantUnknown, null, null));

        await ShouldHoldAsync(null, rows);
    }

    [Fact]
    public async Task PayAsync_ShouldPayAndCloseAndWriteNoStatus_WhenNoTenantIsStoredUnderTheId()
    {
        var record = await SeedRecordAsync(TenantStatus.Degraded);

        (await PayAsync(record)).Should().Be(new DunningPaymentResult(
            DunningWriteOutcome.Applied, null, null, InvoiceStatus.Issued, PaymentStatus.Overdue));

        await ShouldHoldAsync(null, [Paid(record)]);
    }

    [Theory]
    [InlineData(true, false, true, true)] // every open record is paused
    [InlineData(false, false, true, false)] // one still runs
    [InlineData(false, true)] // only a closed one was paused
    [InlineData(false, false)] // no record at all
    public async Task OpenAsync_ShouldSetThePauseFlagFromTheOtherOpenRecords_WhenTheInvoiceIsOverdue(
        bool expected, bool hasClosedPaused, params bool[] open)
    {
        await SeedTenantAsync(TenantStatus.Warning);
        foreach (var isPaused in open)
            await SeedRecordAsync(TenantStatus.Warning, isPaused);
        if (hasClosedPaused)
            await PayAsync(await SeedRecordAsync(TenantStatus.Warning, isPaused: true));
        var invoice = await SeedInvoiceAsync();
        // The caller's own flag does not count.
        var record = Changed(NewRecord(invoice), r => r.IsPaused = !expected);

        (await NewWriter().OpenAsync(record, default)).Outcome.Should().Be(DunningWriteOutcome.Applied);

        (await Dunning.GetByInvoiceAsync(invoice.Value, default)).Should().BeEquivalentTo(
            Changed(NewRecord(invoice), r => r.IsPaused = expected));
        record.IsPaused.Should().Be(expected, "the caller can tell how it was stored");
    }

    [Theory]
    [InlineData(InvoiceStatus.Draft, PaymentStatus.Current)]
    [InlineData(InvoiceStatus.Paid, PaymentStatus.Current)]
    [InlineData(InvoiceStatus.Void, PaymentStatus.WrittenOff)]
    public async Task OpenAsync_ShouldWriteNothing_WhenTheInvoiceIsNotIssued(InvoiceStatus status, PaymentStatus payment)
    {
        await SeedTenantAsync(TenantStatus.Active);
        var invoice = await SeedInvoiceAsync(status, payment);

        (await NewWriter().OpenAsync(NewRecord(invoice), default)).Should().Be(
            new DunningWriteResult(DunningWriteOutcome.NotDue, TenantStatus.Active, TenantStatus.Active));

        await ShouldHoldAsync(TenantStatus.Active, [(Row(invoice, status, payment), null)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenAsync_ShouldWriteNoSecondRecord_WhenTheInvoiceHasOne(bool isActive)
    {
        await SeedTenantAsync(TenantStatus.Active);
        var record = Changed(await SeedRecordAsync(TenantStatus.Degraded), r => r.IsActive = isActive);
        await Dunning.UpsertAsync(record, default);
        var invoice = EntityId.From(record.InvoiceId);

        (await NewWriter().OpenAsync(NewRecord(invoice), default)).Outcome.Should().Be(DunningWriteOutcome.NotDue);

        await ShouldHoldAsync(TenantStatus.Active, [(Row(invoice, payment: PaymentStatus.Overdue), record)]);
        (await Dunning.ListActiveAsync(default)).Count(r => r.TenantId == _tenant.Value).Should().Be(isActive ? 1 : 0);
    }

    [Theory]
    [InlineData(TenantStatus.Degraded, true, true)] // paused
    [InlineData(TenantStatus.Suspended, false, true)] // at another stage
    [InlineData(TenantStatus.Degraded, false, false)] // closed
    public async Task MoveStageAsync_ShouldWriteNothing_WhenTheRecordIsNotAsTheCallerReadIt(
        TenantStatus stage, bool isPaused, bool isActive)
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var record = Changed(await SeedRecordAsync(stage, isPaused), r => r.IsActive = isActive);
        await Dunning.UpsertAsync(record, default);

        (await RunAsync(NewWriter(), Unit.Move, record, default)).Should().Be(
            new DunningWriteResult(DunningWriteOutcome.NotDue, TenantStatus.Degraded, TenantStatus.Degraded));

        await ShouldHoldAsync(
            TenantStatus.Degraded, [(Row(EntityId.From(record.InvoiceId), payment: PaymentStatus.Overdue), record)]);
    }

    [Fact]
    public async Task MoveStageAsync_ShouldLeaveTheInvoiceAndTheStatus_WhenItsRecordWriteChangesNoRow()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var record = await SeedRecordAsync(TenantStatus.Degraded);
        // As a payment of an unknown tenant would, which holds nothing: it closes the record after the unit read it.
        var writer = NewWriter(beforeRecordWritten: () => Dunning.UpsertAsync(Closed(record), default));

        (await RunAsync(writer, Unit.Move, record, default)).Should().Be(
            new DunningWriteResult(DunningWriteOutcome.NotDue, TenantStatus.Degraded, TenantStatus.Degraded));

        await ShouldHoldAsync(
            TenantStatus.Degraded, [(Row(EntityId.From(record.InvoiceId), payment: PaymentStatus.Overdue), Closed(record))]);
    }

    [Fact]
    public async Task MoveStageAsync_ShouldLeaveTheInvoice_WhenItIsNoLongerIssued()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var record = await SeedRecordAsync(TenantStatus.Degraded);
        var paid = Row(EntityId.From(record.InvoiceId), InvoiceStatus.Paid);
        await Invoices.SaveAsync(paid, default);

        (await RunAsync(NewWriter(), Unit.Move, record, default)).Outcome.Should().Be(DunningWriteOutcome.Applied);

        await ShouldHoldAsync(TenantStatus.Suspended, [(paid, Moved(record))]);
    }

    [Fact]
    public async Task PayAsync_ShouldLeaveTheInvoiceVoid_WhenItWasVoided()
    {
        await SeedTenantAsync(TenantStatus.Warning);
        var record = await SeedRecordAsync(TenantStatus.Warning);
        var voided = Row(EntityId.From(record.InvoiceId), InvoiceStatus.Void, PaymentStatus.WrittenOff);
        await Invoices.SaveAsync(voided, default);

        (await PayAsync(record)).Should().Be(new DunningPaymentResult(
            DunningWriteOutcome.Applied, TenantStatus.Warning, TenantStatus.Active, InvoiceStatus.Void, PaymentStatus.WrittenOff));

        await ShouldHoldAsync(TenantStatus.Active, [(voided, Closed(record))]);
    }

    [Fact]
    public async Task PayAsync_ShouldWriteNothing_WhenTheInvoiceIsNotStored()
    {
        await SeedTenantAsync(TenantStatus.Warning);
        var record = NewRecord(EntityId.New());
        await Dunning.UpsertAsync(record, default);

        (await PayAsync(record)).Should().Be(
            new DunningPaymentResult(DunningWriteOutcome.NotDue, TenantStatus.Warning, TenantStatus.Warning, null, null));

        (await Dunning.GetByInvoiceAsync(record.InvoiceId, default)).Should().BeEquivalentTo(record);
        await ShouldHoldAsync(TenantStatus.Warning, []);
    }

    [Theory]
    [InlineData(Unit.Open)]
    [InlineData(Unit.Move)]
    [InlineData(Unit.Pay)]
    public async Task Unit_ShouldLeaveEveryRowAsItWasAndLandWhenRepeated_WhenTheStatusWriteFails(Unit unit)
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var (record, invoice, rows) = await SeedForAsync();
        var failing = NewWriter(beforeStatusWritten: () => throw new IOException("the status cannot be written"));

        var act = () => RunAsync(failing, unit, record, invoice);

        await act.Should().ThrowAsync<IOException>();
        await ShouldHoldAsync(TenantStatus.Degraded, rows);

        (await RunAsync(NewWriter(), unit, record, invoice)).Outcome.Should().Be(DunningWriteOutcome.Applied);
        await ShouldHoldAsync(
            unit switch { Unit.Open => TenantStatus.Degraded, Unit.Move => TenantStatus.Suspended, _ => TenantStatus.Active },
            unit switch
            {
                Unit.Open => [rows[0], (Row(invoice, payment: PaymentStatus.Overdue), NewRecord(invoice))],
                Unit.Move => [(Row(EntityId.From(record.InvoiceId), payment: PaymentStatus.Delinquent), Moved(record)), rows[1]],
                _ => [Paid(record), rows[1]],
            });
    }

    [Fact]
    public async Task MoveStageAsync_ShouldLeaveEveryRowAsItWas_WhenItIsCancelledBeforeTheStatusWrite()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var (record, _, rows) = await SeedForAsync();
        using var cancel = new CancellationTokenSource();
        var writer = NewWriter(beforeStatusWritten: cancel.CancelAsync);

        var act = () => writer.MoveStageAsync(
            _tenant, record.DunningId, TenantStatus.Degraded, TenantStatus.Suspended, PaymentStatus.Delinquent, At, cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await ShouldHoldAsync(TenantStatus.Degraded, rows);
    }

    /// <summary>One open record at Degraded, for a move or a payment, and one overdue invoice with no record, for an opening.</summary>
    private async Task<(DunningRecord Record, EntityId Invoice, (Invoice, DunningRecord?)[] Rows)> SeedForAsync()
    {
        var record = await SeedRecordAsync(TenantStatus.Degraded);
        var invoice = await SeedInvoiceAsync();
        return (record, invoice, [(Row(EntityId.From(record.InvoiceId), payment: PaymentStatus.Overdue), record), (Row(invoice), null)]);
    }

    private async Task<DunningWriteResult> RunAsync(ITenantDunningWriter writer, Unit unit, DunningRecord record, EntityId invoice)
    {
        switch (unit)
        {
            case Unit.Open:
                return await writer.OpenAsync(NewRecord(invoice), default);
            case Unit.Move:
                return await writer.MoveStageAsync(
                    _tenant, record.DunningId, TenantStatus.Degraded, TenantStatus.Suspended, PaymentStatus.Delinquent, At, default);
            default:
                var paid = await writer.PayAsync(_tenant, EntityId.From(record.InvoiceId), At, isPartnerCustomer: false, default);
                return new DunningWriteResult(paid.Outcome, paid.StatusBefore, paid.StatusAfter);
        }
    }

    private Task<DunningPaymentResult> PayAsync(DunningRecord record, bool isPartnerCustomer = false) =>
        NewWriter().PayAsync(_tenant, EntityId.From(record.InvoiceId), At, isPartnerCustomer, default);

    private async Task SeedTenantAsync(TenantStatus status) => await Tenants.UpsertAsync(BillingRows.Tenant(_tenant, status), default);

    private async Task<EntityId> SeedInvoiceAsync(
        InvoiceStatus status = InvoiceStatus.Issued, PaymentStatus payment = PaymentStatus.Current)
    {
        var id = EntityId.New();
        await Invoices.SaveAsync(Row(id, status, payment), default);
        return id;
    }

    private async Task<DunningRecord> SeedRecordAsync(TenantStatus stage, bool isPaused = false)
    {
        var record = Changed(NewRecord(await SeedInvoiceAsync(payment: PaymentStatus.Overdue)), r =>
        {
            r.CurrentStage = stage;
            r.IsPaused = isPaused;
        });
        await Dunning.UpsertAsync(record, default);
        return record;
    }

    private async Task<List<(Invoice, DunningRecord?)>> SeedOthersAsync(TenantStatus[] stages)
    {
        var rows = new List<(Invoice, DunningRecord?)>();
        foreach (var stage in stages)
        {
            var record = await SeedRecordAsync(stage);
            rows.Add((Row(EntityId.From(record.InvoiceId), payment: PaymentStatus.Overdue), record));
        }

        return rows;
    }

    private Invoice Row(EntityId id, InvoiceStatus status = InvoiceStatus.Issued, PaymentStatus payment = PaymentStatus.Current) =>
        BillingRows.Invoice(_tenant, status, payment, id, dueDate: BillingRows.T0);

    // As the settlement leaves an issued one.
    private Invoice Voided(EntityId id)
    {
        var invoice = Row(id);
        invoice.Status = InvoiceStatus.Void;
        invoice.PaymentStatus = PaymentStatus.WrittenOff;
        return invoice;
    }

    // The id comes from the invoice, so the record a unit stored can be written down again.
    private DunningRecord NewRecord(EntityId invoice) => new()
    {
        DunningId = $"d-{invoice.Value}",
        TenantId = _tenant.Value,
        InvoiceId = invoice.Value,
        CurrentStage = TenantStatus.Warning,
        StartedAt = BillingRows.T0,
    };

    private static DunningRecord Changed(DunningRecord record, Action<DunningRecord> change)
    {
        var copy = new DunningRecord
        {
            DunningId = record.DunningId,
            TenantId = record.TenantId,
            InvoiceId = record.InvoiceId,
            CurrentStage = record.CurrentStage,
            StartedAt = record.StartedAt,
            EscalatedAt = record.EscalatedAt,
            ResolvedAt = record.ResolvedAt,
            IsPaused = record.IsPaused,
            IsActive = record.IsActive,
        };
        change(copy);
        return copy;
    }

    private static DunningRecord Moved(DunningRecord record) => Changed(record, r =>
    {
        r.CurrentStage = TenantStatus.Suspended;
        r.EscalatedAt = At;
    });

    private static DunningRecord Closed(DunningRecord record) => Changed(record, r =>
    {
        r.IsActive = false;
        r.ResolvedAt = At;
    });

    private (Invoice, DunningRecord?) Paid(DunningRecord record)
    {
        var invoice = Row(EntityId.From(record.InvoiceId));
        invoice.Status = InvoiceStatus.Paid;
        invoice.PaidAt = At;
        return (invoice, Closed(record));
    }

    /// <summary>Every invoice of the tenant with its record, and the tenant's status; null for no tenant.</summary>
    private async Task ShouldHoldAsync(TenantStatus? status, IReadOnlyList<(Invoice Invoice, DunningRecord? Record)> rows)
    {
        (await Tenants.GetAsync(_tenant.Value, default))?.Status.Should().Be(status);
        ((await Tenants.GetAsync(_tenant.Value, default)) is null).Should().Be(status is null);
        (await Invoices.ListAsync(_tenant, 1, 50, default)).Should().BeEquivalentTo(rows.Select(r => r.Invoice));
        foreach (var (invoice, record) in rows)
            (await Dunning.GetByInvoiceAsync(invoice.InvoiceId.Value, default)).Should().BeEquivalentTo(record);
    }
}
