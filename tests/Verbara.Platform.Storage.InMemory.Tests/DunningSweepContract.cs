using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.TestSupport;

/// <summary>
/// tenant-status-follows-the-worst-overdue-invoice task 2.3 (design D1, D2, D5, D7, D8), run over both storages: what one
/// cycle of <see cref="DunningService"/> leaves in the records, the invoices and the tenant's status, which suspension
/// handlers it runs and what it logs. Every assertion is about the test's own tenants.
/// </summary>
/// <remarks>Linked into Verbara.Platform.Storage.Postgres.Tests.</remarks>
public abstract class DunningSweepContract
{
    private static readonly DateTimeOffset Now = BillingRows.T0;

    private readonly Recorder _recorder = new();
    private readonly string _tenant = BillingRows.NewTenant().Value;

    protected abstract IInvoiceStore Invoices { get; }

    protected abstract IDunningStore Dunning { get; }

    protected abstract ITenantStore Tenants { get; }

    protected abstract ITenantBillingSettlementWriter Settlement { get; }

    /// <summary>The hook runs before the status is written, when all the rest of the unit is.</summary>
    protected abstract ITenantDunningWriter NewWriter(Func<Task>? beforeStatusWritten = null);

    // ─── The worst open record decides the status ─────

    [Fact]
    public async Task ProcessDunningCycle_ShouldKeepTheTenantSuspended_WhenASecondInvoiceBecomesOverdue()
    {
        await SeedTenantAsync(TenantStatus.Suspended);
        await SeedRecordAsync(TenantStatus.Suspended, overdueDays: 20);
        var second = await SeedInvoiceAsync(overdueDays: 1);

        await SweepAsync();

        var record = await RecordOfAsync(second);
        record!.CurrentStage.Should().Be(TenantStatus.Warning);
        record.IsActive.Should().BeTrue();
        record.StartedAt.Should().Be(Now.AddDays(-1));
        (await PaymentOfAsync(second)).Should().Be(PaymentStatus.Overdue);
        (await StatusAsync()).Should().Be(TenantStatus.Suspended);
        _recorder.Lifecycle.Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldKeepTheTenantSuspended_WhenALighterRecordMovesBelowTheWorst()
    {
        await SeedTenantAsync(TenantStatus.Suspended);
        await SeedRecordAsync(TenantStatus.Suspended, overdueDays: 20);
        var lighter = await SeedRecordAsync(TenantStatus.Warning, overdueDays: 10);

        await SweepAsync();

        (await RecordOfAsync(lighter))!.CurrentStage.Should().Be(TenantStatus.Degraded);
        (await StatusAsync()).Should().Be(TenantStatus.Suspended);
    }

    // ─── A status set by hand ─────

    [Fact]
    public async Task ProcessDunningCycle_ShouldKeepASuspensionSetByHand_WhenAnInvoiceBecomesOverdue()
    {
        await SeedTenantAsync(TenantStatus.Suspended);
        var invoice = await SeedInvoiceAsync(overdueDays: 1);

        await SweepAsync();

        (await RecordOfAsync(invoice))!.CurrentStage.Should().Be(TenantStatus.Warning);
        (await StatusAsync()).Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldKeepAnActivationSetByHand_WhenTheWorstStageDoesNotGetWorse()
    {
        await SeedTenantAsync(TenantStatus.Active);
        await SeedRecordAsync(TenantStatus.Suspended, overdueDays: 20);

        await SweepAsync();
        (await StatusAsync()).Should().Be(TenantStatus.Active, "nothing is new");

        var second = await SeedInvoiceAsync(overdueDays: 1);
        await SweepAsync();

        (await RecordOfAsync(second))!.CurrentStage.Should().Be(TenantStatus.Warning);
        (await StatusAsync()).Should().Be(TenantStatus.Active, "the new record is lighter than the worst");
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldEndAnActivationSetByHand_WhenTheWorstRecordMoves()
    {
        await SeedTenantAsync(TenantStatus.Active);
        var record = await SeedRecordAsync(TenantStatus.Suspended, overdueDays: 31);

        await SweepAsync();

        (await RecordOfAsync(record))!.CurrentStage.Should().Be(TenantStatus.PendingDeletion);
        (await PaymentOfAsync(record)).Should().Be(PaymentStatus.WrittenOff);
        (await StatusAsync()).Should().Be(TenantStatus.PendingDeletion);
    }

    // ─── A record that opens under a pause ─────

    [Fact]
    public async Task ProcessDunningCycle_ShouldOpenAPausedRecordAndLeaveItAtItsStage_WhenEveryOpenRecordIsPaused()
    {
        await SeedTenantAsync(TenantStatus.Warning);
        await SeedRecordAsync(TenantStatus.Warning, overdueDays: 5, isPaused: true);
        await SeedRecordAsync(TenantStatus.Warning, overdueDays: 4, isPaused: true);
        var third = await SeedInvoiceAsync(overdueDays: 1);

        await SweepAsync();
        await ShouldBePausedAtWarningAsync();
        _recorder.Lines(LogLevel.Information, _tenant).Should().ContainSingle().Which.Should().Contain(third.Value);

        await SweepAsync(at: Now.AddDays(20));
        await ShouldBePausedAtWarningAsync();

        async Task ShouldBePausedAtWarningAsync()
        {
            var record = await RecordOfAsync(third);
            record!.IsActive.Should().BeTrue();
            record.IsPaused.Should().BeTrue();
            record.CurrentStage.Should().Be(TenantStatus.Warning);
            (await Dunning.GetActiveAsync(_tenant))!.IsPaused.Should().BeTrue("no record of the tenant runs");
        }
    }

    [Theory]
    [InlineData(true)]  // one of the two open records still runs
    [InlineData(false)] // the only record was paused and is closed
    public async Task ProcessDunningCycle_ShouldOpenARunningRecord_WhenNotEveryOpenRecordIsPaused(bool anotherRuns)
    {
        await SeedTenantAsync(TenantStatus.Warning);
        var paused = await SeedRecordAsync(TenantStatus.Warning, overdueDays: 5, isPaused: true);
        if (anotherRuns)
            await SeedRecordAsync(TenantStatus.Warning, overdueDays: 4);
        else
            await PayAsync(paused);
        var invoice = await SeedInvoiceAsync(overdueDays: 1);

        await SweepAsync();

        var record = await RecordOfAsync(invoice);
        record!.IsActive.Should().BeTrue();
        record.IsPaused.Should().BeFalse();
        _recorder.Lines(LogLevel.Information, _tenant).Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldMoveARecordOpenedPaused_WhenTheTenantsDunningIsResumed()
    {
        await SeedTenantAsync(TenantStatus.Warning);
        var first = await SeedRecordAsync(TenantStatus.Warning, overdueDays: 5);
        await Dunning.SetPausedAsync(_tenant, true);
        var second = await SeedInvoiceAsync(overdueDays: 1);
        await SweepAsync();

        (await Dunning.SetPausedAsync(_tenant, false)).Should().HaveCount(2).And.OnlyContain(c => c.WasPaused && !c.Record.IsPaused);
        await SweepAsync(at: Now.AddDays(7));

        (await RecordOfAsync(first))!.CurrentStage.Should().Be(TenantStatus.Degraded);
        (await RecordOfAsync(second))!.CurrentStage.Should().Be(TenantStatus.Degraded, "its age counts from the due date");
    }

    // ─── One unit, and what changed since the sweep read ─────

    [Fact]
    public async Task ProcessDunningCycle_ShouldWriteNothingAndLandInTheNextCycle_WhenTheStatusWriteFails()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var record = await SeedRecordAsync(TenantStatus.Degraded, overdueDays: 15);
        var fail = true;
        var writer = NewWriter(beforeStatusWritten: () => fail ? throw new IOException("no write") : Task.CompletedTask);

        await SweepAsync(writer);

        (await RecordOfAsync(record))!.CurrentStage.Should().Be(TenantStatus.Degraded);
        (await PaymentOfAsync(record)).Should().Be(PaymentStatus.Overdue);
        (await StatusAsync()).Should().Be(TenantStatus.Degraded);
        _recorder.Lifecycle.Should().BeEmpty();

        fail = false;
        await SweepAsync(writer);

        (await RecordOfAsync(record))!.CurrentStage.Should().Be(TenantStatus.Suspended);
        (await PaymentOfAsync(record)).Should().Be(PaymentStatus.Delinquent);
        (await StatusAsync()).Should().Be(TenantStatus.Suspended);
        _recorder.Lifecycle.Should().Equal($"suspended:{_tenant}");
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldNotMoveTheRecord_WhenItIsPausedAfterTheSweepListedIt()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var record = await SeedRecordAsync(TenantStatus.Degraded, overdueDays: 15);

        await SweepAsync(crossed: new CrossedDunningStore(Dunning)
        {
            AfterActiveList = () => Dunning.SetPausedAsync(_tenant, true),
        });

        var stored = await RecordOfAsync(record);
        stored!.IsPaused.Should().BeTrue();
        stored.CurrentStage.Should().Be(TenantStatus.Degraded);
        (await PaymentOfAsync(record)).Should().Be(PaymentStatus.Overdue);
        (await StatusAsync()).Should().Be(TenantStatus.Degraded);
        _recorder.Lifecycle.Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldLeaveThePayment_WhenTheInvoiceIsPaidAfterTheSweepListedItsRecord()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var record = await SeedRecordAsync(TenantStatus.Degraded, overdueDays: 15);

        await SweepAsync(crossed: new CrossedDunningStore(Dunning) { AfterActiveList = () => PayAsync(record) });

        var invoice = await InvoiceAsync(record);
        invoice.Status.Should().Be(InvoiceStatus.Paid);
        invoice.PaymentStatus.Should().Be(PaymentStatus.Current);
        (await RecordOfAsync(record))!.IsActive.Should().BeFalse();
        (await StatusAsync()).Should().Be(TenantStatus.Active);
        _recorder.Lifecycle.Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldStoreOneRecord_WhenAnotherSweepOpensItFirst()
    {
        await SeedTenantAsync(TenantStatus.Active);
        var invoice = await SeedInvoiceAsync(overdueDays: 1);

        // The other replica's whole cycle, right after this one found no record.
        await SweepAsync(crossed: new CrossedDunningStore(Dunning) { AfterInvoiceLookup = (1, () => SweepAsync()) });

        (await Dunning.ListActiveAsync()).Count(r => r.InvoiceId == invoice.Value).Should().Be(1);
        (await StatusAsync()).Should().Be(TenantStatus.Warning);
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldOpenNothing_WhenTheTenantIsDeletedAndSettledAfterTheSweepSawItLive()
    {
        await SeedTenantAsync(TenantStatus.Active);
        EntityId[] invoices = [await SeedInvoiceAsync(overdueDays: 1), await SeedInvoiceAsync(overdueDays: 1)];

        // At the second invoice the cycle has already decided that the tenant is live.
        await SweepAsync(crossed: new CrossedDunningStore(Dunning)
        {
            AfterInvoiceLookup = (2, async () =>
            {
                await Tenants.UpdateStatusAsync(_tenant, TenantStatus.Deleted);
                await BillingRows.SettleAsync(Settlement, new TenantId(_tenant), Now);
            }),
        });

        var records = new[] { await RecordOfAsync(invoices[0]), await RecordOfAsync(invoices[1]) };
        records.Should().ContainSingle(r => r != null, "the one that opened before the delete").Which!.IsActive.Should().BeFalse();
        foreach (var id in invoices)
            (await InvoiceAsync(id)).Status.Should().Be(InvoiceStatus.Void);
        (await StatusAsync()).Should().Be(TenantStatus.Deleted);
    }

    // ─── Only for a stored tenant ─────

    [Fact]
    public async Task ProcessDunningCycle_ShouldWriteNothingAndWarnOncePerCycle_WhenNoTenantIsStoredUnderTheId()
    {
        EntityId[] overdue = [await SeedInvoiceAsync(overdueDays: 1), await SeedInvoiceAsync(overdueDays: 2)];
        var old = await SeedRecordAsync(TenantStatus.Degraded, overdueDays: 15);

        await SweepAsync();

        foreach (var id in overdue)
        {
            (await RecordOfAsync(id)).Should().BeNull();
            (await InvoiceAsync(id)).Status.Should().Be(InvoiceStatus.Issued);
            (await PaymentOfAsync(id)).Should().Be(PaymentStatus.Current);
        }

        (await RecordOfAsync(old))!.CurrentStage.Should().Be(TenantStatus.Degraded);
        (await PaymentOfAsync(old)).Should().Be(PaymentStatus.Overdue);
        (await Tenants.GetAsync(_tenant)).Should().BeNull();
        _recorder.Lifecycle.Should().BeEmpty();
        _recorder.Lines(LogLevel.Warning, _tenant).Should().ContainSingle();

        await SweepAsync();
        _recorder.Lines(LogLevel.Warning, _tenant).Should().HaveCount(2, "one for each cycle");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ProcessDunningCycle_ShouldWarnOnlyAboutARunningRecord_WhenNoTenantIsStoredUnderTheId(bool isPaused, int warnings)
    {
        var record = await SeedRecordAsync(TenantStatus.Degraded, overdueDays: 15, isPaused);

        await SweepAsync();

        (await RecordOfAsync(record))!.CurrentStage.Should().Be(TenantStatus.Degraded);
        _recorder.Lines(LogLevel.Warning, _tenant).Should().HaveCount(warnings);
        _recorder.Lifecycle.Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldOpenTheRecord_WhenTheTenantIsCreatedAfterASweepPassedItOver()
    {
        var invoice = await SeedInvoiceAsync(overdueDays: 1);
        await SweepAsync();
        (await RecordOfAsync(invoice)).Should().BeNull();

        await SeedTenantAsync(TenantStatus.Active);
        await SweepAsync();

        (await RecordOfAsync(invoice))!.CurrentStage.Should().Be(TenantStatus.Warning);
        (await StatusAsync()).Should().Be(TenantStatus.Warning);
    }

    // ─── Suspension handlers ─────

    [Fact]
    public async Task ProcessDunningCycle_ShouldRunNoHandler_WhenARecordReachesSuspensionUnderASuspendedTenant()
    {
        await SeedTenantAsync(TenantStatus.Suspended);
        await SeedRecordAsync(TenantStatus.Suspended, overdueDays: 20);
        var second = await SeedRecordAsync(TenantStatus.Degraded, overdueDays: 15);

        await SweepAsync();

        (await RecordOfAsync(second))!.CurrentStage.Should().Be(TenantStatus.Suspended);
        _recorder.Lifecycle.Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldRunTheHandlersOnce_WhenTwoRecordsReachSuspensionInOneCycle()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        await SeedRecordAsync(TenantStatus.Degraded, overdueDays: 15);
        await SeedRecordAsync(TenantStatus.Degraded, overdueDays: 16);

        await SweepAsync();

        (await StatusAsync()).Should().Be(TenantStatus.Suspended);
        _recorder.Lifecycle.Should().Equal($"suspended:{_tenant}");
    }

    /// <summary>Runs one cycle and returns the lines it logged at <paramref name="level"/> that hold <paramref name="text"/>.</summary>
    protected async Task<IReadOnlyList<string>> SweepAndReadLogAsync(LogLevel level, string text)
    {
        await SweepAsync();
        return _recorder.Lines(level, text);
    }

    protected async Task<EntityId> SeedInvoiceAsync(
        int overdueDays, PaymentStatus payment = PaymentStatus.Current, string? tenant = null, DateTimeOffset? periodStart = null)
    {
        var id = EntityId.New();
        await Invoices.SaveAsync(
            BillingRows.Invoice(
                new TenantId(tenant ?? _tenant), InvoiceStatus.Issued, payment, id, dueDate: Now.AddDays(-overdueDays), periodStart: periodStart),
            default);
        return id;
    }

    /// <summary>A record at <paramref name="stage"/> for <paramref name="invoice"/>, or for a new invoice.</summary>
    protected async Task<EntityId> SeedRecordAsync(
        TenantStatus stage, int overdueDays, bool isPaused = false, string? tenant = null, EntityId? invoice = null)
    {
        var id = invoice ?? await SeedInvoiceAsync(overdueDays, PaymentStatus.Overdue, tenant);
        await Dunning.UpsertAsync(new DunningRecord
        {
            DunningId = Guid.NewGuid().ToString("N"),
            TenantId = tenant ?? _tenant,
            InvoiceId = id.Value,
            CurrentStage = stage,
            StartedAt = Now.AddDays(-overdueDays),
            IsPaused = isPaused,
        });
        return id;
    }

    protected async Task SeedTenantAsync(TenantStatus status, string? tenant = null) =>
        await Tenants.UpsertAsync(BillingRows.Tenant(new TenantId(tenant ?? _tenant), status));

    private Task<DunningPaymentResult> PayAsync(EntityId invoice) =>
        NewWriter().PayAsync(new TenantId(_tenant), invoice, Now, isPartnerCustomer: false, default);

    private Task<DunningRecord?> RecordOfAsync(EntityId invoice) => Dunning.GetByInvoiceAsync(invoice.Value);

    private async Task<Invoice> InvoiceAsync(EntityId id) => (await Invoices.GetByIdAsync(new TenantId(_tenant), id, default))!;

    private async Task<PaymentStatus> PaymentOfAsync(EntityId id) => (await InvoiceAsync(id)).PaymentStatus;

    private async Task<TenantStatus> StatusAsync() => (await Tenants.GetAsync(_tenant))!.Status;

    private async Task SweepAsync(ITenantDunningWriter? writer = null, CrossedDunningStore? crossed = null, DateTimeOffset? at = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Invoices);
        services.AddSingleton(crossed ?? Dunning);
        services.AddSingleton(Tenants);
        services.AddSingleton(writer ?? NewWriter());
        services.AddSingleton<ITenantLifecycleDispatcher>(_recorder);
        services.AddSingleton<IClock>(new FixedClock(at ?? Now));
        await using var provider = services.BuildServiceProvider();
        using var sweep = new DunningService(
            provider.GetRequiredService<IServiceScopeFactory>(), _recorder, Options.Create(new DunningConfig()));

        await sweep.ProcessDunningCycleAsync(default);

        (crossed?.Crossed ?? true).Should().BeTrue("the other writer ran in the middle of the cycle");
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    /// <summary>The lifecycle dispatches and the log lines of every cycle of one test.</summary>
    private sealed class Recorder : ITenantLifecycleDispatcher, ILogger<DunningService>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public List<string> Lifecycle { get; } = [];

        public IReadOnlyList<string> Lines(LogLevel level, string text) =>
            [.. _lines.Where(l => l.Level == level && l.Text.Contains(text, StringComparison.Ordinal)).Select(l => l.Text)];

        public ValueTask CreatedAsync(Tenant tenant, CancellationToken ct) => Add($"created:{tenant.TenantId}");

        public ValueTask SuspendedAsync(string tenantId, CancellationToken ct) => Add($"suspended:{tenantId}");

        public ValueTask DeletedAsync(string tenantId, CancellationToken ct) => Add($"deleted:{tenantId}");

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Add((logLevel, formatter(state, exception)));

        private ValueTask Add(string call)
        {
            Lifecycle.Add(call);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The storage's own dunning store, with another writer that lands once, right after a chosen read of the sweep.</summary>
    private sealed class CrossedDunningStore(IDunningStore inner) : IDunningStore
    {
        private int _lookups;

        public Func<Task>? AfterActiveList { get; init; }

        /// <summary>Which look for an invoice's record it follows, counted from 1, and what then lands.</summary>
        public (int Nth, Func<Task> Land)? AfterInvoiceLookup { get; init; }

        public bool Crossed { get; private set; }

        public async Task<IReadOnlyList<DunningRecord>> ListActiveAsync(CancellationToken ct = default)
        {
            var read = await inner.ListActiveAsync(ct);
            if (AfterActiveList is not null)
                await LandAsync(AfterActiveList);
            return read;
        }

        public async Task<DunningRecord?> GetByInvoiceAsync(string invoiceId, CancellationToken ct = default)
        {
            var read = await inner.GetByInvoiceAsync(invoiceId, ct);
            if (AfterInvoiceLookup is { } crossing && ++_lookups == crossing.Nth)
                await LandAsync(crossing.Land);
            return read;
        }

        public Task<DunningRecord?> GetActiveAsync(string tenantId, CancellationToken ct = default) => inner.GetActiveAsync(tenantId, ct);

        public Task UpsertAsync(DunningRecord record, CancellationToken ct = default) => inner.UpsertAsync(record, ct);

        public Task<IReadOnlyList<DunningPauseChange>> SetPausedAsync(string tenantId, bool isPaused, CancellationToken ct = default) =>
            inner.SetPausedAsync(tenantId, isPaused, ct);

        private async Task LandAsync(Func<Task> land)
        {
            await land();
            Crossed = true;
        }
    }
}
