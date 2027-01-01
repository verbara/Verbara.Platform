using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// tenant-delete-settles-billing tasks 1.3 and 1.4 (design D4, D5), run against both implementations: a stored
/// <c>Void</c> invoice and a stored inactive dunning record keep every column whatever is written over them, a live one
/// still moves, and a closed record is still found by its invoice. Also dunning-routes-with-several-overdue-invoices: the
/// leading record of a tenant that has several, and the pause of all of them. A record's write keeps the stored pause flag:
/// only <see cref="IDunningStore.SetPausedAsync"/> changes it.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests.</remarks>
public abstract class BillingClosedRowStoreContract
{
    private static readonly DateTimeOffset ResolvedAt = BillingRows.T0.AddDays(10);

    private readonly TenantId _tenant = BillingRows.NewTenant();

    protected abstract IInvoiceStore Invoices { get; }

    protected abstract IDunningStore Dunning { get; }

    [Fact]
    public async Task SaveAsync_ShouldLeaveEveryColumn_WhenTheStoredInvoiceIsVoid()
    {
        var id = EntityId.New();
        await Invoices.SaveAsync(BillingRows.Invoice(_tenant, InvoiceStatus.Issued, PaymentStatus.Overdue, id), default);
        var stale = await Invoices.GetByIdAsync(_tenant, id, default);
        await Invoices.SaveAsync(BillingRows.Invoice(_tenant, InvoiceStatus.Void, PaymentStatus.WrittenOff, id), default);

        // A worker changes the invoice it read before the close, then saves it.
        stale!.Status = InvoiceStatus.Issued;
        stale.PaymentStatus = PaymentStatus.Delinquent;
        stale.DueDate = BillingRows.T0.AddDays(30);
        await ShouldBeVoidAsync(id);
        await Invoices.SaveAsync(stale, default);
        await ShouldBeVoidAsync(id);

        await Invoices.SaveAsync(
            BillingRows.Invoice(_tenant, InvoiceStatus.Issued, PaymentStatus.Current, id, total: 99m, dueDate: BillingRows.T0), default);
        await ShouldBeVoidAsync(id);
    }

    [Fact]
    public async Task SaveAsync_ShouldWriteEveryColumn_WhenTheStoredInvoiceIsDraft()
    {
        var id = EntityId.New();
        await Invoices.SaveAsync(BillingRows.Invoice(_tenant, InvoiceStatus.Draft, id: id), default);

        Invoice Issued() => BillingRows.Invoice(
            _tenant, InvoiceStatus.Issued, PaymentStatus.Overdue, id, total: 99m, dueDate: BillingRows.T0.AddDays(30));
        await Invoices.SaveAsync(Issued(), default);

        (await Invoices.GetByIdAsync(_tenant, id, default)).Should().BeEquivalentTo(Issued());
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldLeaveEveryColumn_WhenTheStoredInvoiceIsVoid()
    {
        var id = EntityId.New();
        await Invoices.SaveAsync(BillingRows.Invoice(_tenant, InvoiceStatus.Void, PaymentStatus.WrittenOff, id), default);

        await Invoices.UpdateStatusAsync(_tenant, id, InvoiceStatus.Paid, default);

        await ShouldBeVoidAsync(id);
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldWriteTheStatus_WhenTheStoredInvoiceIsIssued()
    {
        var id = EntityId.New();
        await Invoices.SaveAsync(BillingRows.Invoice(_tenant, InvoiceStatus.Issued, id: id), default);

        await Invoices.UpdateStatusAsync(_tenant, id, InvoiceStatus.Paid, default);

        (await Invoices.GetByIdAsync(_tenant, id, default))!.Status.Should().Be(InvoiceStatus.Paid);
    }

    [Fact]
    public async Task UpsertAsync_ShouldLeaveEveryColumn_WhenTheStoredRecordIsClosed()
    {
        var active = BillingRows.Record(_tenant, EntityId.New());
        await Dunning.UpsertAsync(active, default);
        var stale = (await Dunning.ListActiveAsync(default)).Single(r => r.DunningId == active.DunningId);
        DunningRecord Closed() => BillingRows.Record(
            _tenant, EntityId.From(active.InvoiceId), isActive: false, resolvedAt: ResolvedAt, id: active.DunningId);
        await Dunning.UpsertAsync(Closed(), default);

        // A sweep escalates the record it read before the close.
        stale.CurrentStage = TenantStatus.PendingDeletion;
        stale.EscalatedAt = BillingRows.T0.AddDays(20);
        stale.IsPaused = false;
        await Dunning.UpsertAsync(stale, default);

        (await Dunning.GetActiveAsync(_tenant.Value, default)).Should().BeNull("a closed record is not reopened");
        (await Dunning.GetByInvoiceAsync(active.InvoiceId, default)).Should().BeEquivalentTo(Closed());
    }

    [Fact]
    public async Task UpsertAsync_ShouldWriteEveryColumnButThePauseFlag_WhenTheStoredRecordIsActive()
    {
        var active = BillingRows.Record(_tenant, EntityId.New(), TenantStatus.Warning);
        await Dunning.UpsertAsync(active, default);

        DunningRecord Escalated() => BillingRows.Record(
            _tenant, EntityId.From(active.InvoiceId), TenantStatus.PendingDeletion, id: active.DunningId);
        await Dunning.UpsertAsync(Escalated(), default);

        (await Dunning.GetActiveAsync(_tenant.Value, default)).Should().BeEquivalentTo(Escalated());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpsertAsync_ShouldKeepTheStoredPauseFlag_WhenItIsWrittenFromACopyReadBeforeThePauseChanged(bool pausedNow)
    {
        await Dunning.UpsertAsync(ActiveRecord("r", day: 1, isPaused: !pausedNow), default);
        var stale = (await Dunning.GetActiveAsync(_tenant.Value, default))!;
        await Dunning.SetPausedAsync(_tenant.Value, pausedNow, default);

        stale.CurrentStage = TenantStatus.Degraded;
        stale.EscalatedAt = BillingRows.T0.AddDays(8);
        await Dunning.UpsertAsync(stale, default);

        var expected = ActiveRecord("r", day: 1, isPaused: pausedNow);
        expected.CurrentStage = TenantStatus.Degraded;
        expected.EscalatedAt = BillingRows.T0.AddDays(8);
        (await Dunning.GetActiveAsync(_tenant.Value, default)).Should().BeEquivalentTo(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpsertAsync_ShouldStoreTheFlagItIsGiven_WhenTheRecordIsNew(bool isPaused)
    {
        await Dunning.UpsertAsync(ActiveRecord("new", day: 1, isPaused), default);

        (await Dunning.GetActiveAsync(_tenant.Value, default)).Should().BeEquivalentTo(ActiveRecord("new", day: 1, isPaused));
    }

    [Fact]
    public async Task GetByInvoiceAsync_ShouldFindTheRecord_WhenItIsClosed()
    {
        var closed = BillingRows.Record(_tenant, EntityId.New(), isActive: false, resolvedAt: ResolvedAt);
        await Dunning.UpsertAsync(closed, default);

        (await Dunning.GetByInvoiceAsync(closed.InvoiceId, default)).Should().BeEquivalentTo(closed);
    }

    [Fact]
    public async Task GetActiveAsync_ShouldReturnTheOldestUnpausedRecord_WhenTheTenantHasSeveral()
    {
        // Written in an order that is neither the start's nor the id's.
        await Dunning.UpsertAsync(ActiveRecord("c", day: 2), default);
        await Dunning.UpsertAsync(ActiveRecord("b", day: 1), default);
        await Dunning.UpsertAsync(ActiveRecord("a", day: 1), default);
        await Dunning.UpsertAsync(ActiveRecord("paused", day: 0, isPaused: true), default);

        (await Dunning.GetActiveAsync(_tenant.Value, default))!.DunningId.Should().Be(Id("a"));

        await Dunning.SetPausedAsync(_tenant.Value, true, default);
        (await Dunning.GetActiveAsync(_tenant.Value, default))!.DunningId.Should().Be(Id("paused"), "all are paused now");
    }

    [Fact]
    public async Task SetPausedAsync_ShouldWriteOnlyTheFlagOfTheTenantsActiveRecords_WhenThereAreSeveral()
    {
        var other = BillingRows.NewTenant();
        var foreign = BillingRows.Record(other, EntityId.New());
        var closed = BillingRows.Record(_tenant, EntityId.New(), isActive: false, resolvedAt: ResolvedAt);
        await Dunning.UpsertAsync(foreign, default);
        await Dunning.UpsertAsync(closed, default);
        await Dunning.UpsertAsync(ActiveRecord("late", day: 2, isPaused: true), default);
        await Dunning.UpsertAsync(ActiveRecord("early", day: 1), default);

        var changes = await Dunning.SetPausedAsync(_tenant.Value, true, default);

        changes.Select(c => (c.Record.DunningId, c.WasPaused)).Should().Equal((Id("early"), false), (Id("late"), true));
        changes[0].Record.Should().BeEquivalentTo(ActiveRecord("early", day: 1, isPaused: true));
        (await Dunning.GetByInvoiceAsync(changes[0].Record.InvoiceId, default)).Should().BeEquivalentTo(changes[0].Record);

        (await Dunning.SetPausedAsync(_tenant.Value, false, default)).Should().OnlyContain(c => c.WasPaused && !c.Record.IsPaused);
        (await Dunning.GetByInvoiceAsync(closed.InvoiceId, default)).Should().BeEquivalentTo(closed);
        (await Dunning.GetByInvoiceAsync(foreign.InvoiceId, default)).Should().BeEquivalentTo(foreign);
    }

    [Fact]
    public async Task SetPausedAsync_ShouldReturnNothing_WhenTheTenantHasNoActiveRecord()
    {
        await Dunning.UpsertAsync(BillingRows.Record(_tenant, EntityId.New(), isActive: false, resolvedAt: ResolvedAt), default);

        (await Dunning.SetPausedAsync(_tenant.Value, true, default)).Should().BeEmpty();
    }

    private string Id(string name) => $"{name}-{_tenant.Value}";

    private DunningRecord ActiveRecord(string name, int day, bool isPaused = false) => new()
    {
        DunningId = Id(name),
        TenantId = _tenant.Value,
        InvoiceId = $"invoice-{Id(name)}",
        CurrentStage = TenantStatus.Warning,
        StartedAt = BillingRows.T0.AddDays(day),
        IsPaused = isPaused,
    };

    private async Task ShouldBeVoidAsync(EntityId id) =>
        (await Invoices.GetByIdAsync(_tenant, id, default)).Should().BeEquivalentTo(
            BillingRows.Invoice(_tenant, InvoiceStatus.Void, PaymentStatus.WrittenOff, id));
}
