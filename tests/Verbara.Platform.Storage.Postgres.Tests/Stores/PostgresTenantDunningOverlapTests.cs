using FluentAssertions.Execution;
using Npgsql;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// tenant-status-follows-the-worst-overdue-invoice task 2.2: two writers of one tenant's dunning that overlap on a real
/// Postgres. Each test holds the first one open inside its transaction, starts the second, and lets the first go only when
/// the second has finished or waits for a lock. So every run crosses them, and each test reads both what the second one
/// waited for and what the two of them left.
/// </summary>
[Collection("BillingSettlement")]
[Trait("Category", "Integration")]
public sealed class PostgresTenantDunningOverlapTests(BillingSettlementFixture fixture)
{
    private const string TakesTheTenantsRow = "FROM tenants";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset At = BillingRows.T0.AddDays(20);

    private readonly PostgresInvoiceStore _invoices = new(fixture.DataSource);
    private readonly PostgresDunningStore _dunning = new(fixture.DataSource);
    private readonly PostgresTenantStore _tenants = new(fixture.DataSource);
    private readonly TenantId _tenant = BillingRows.NewTenant();
    private readonly EntityId _overdue = EntityId.New();

    private Task? _second;
    private string? _secondWaitedOn;

    [Fact]
    public async Task MoveStageAsync_ShouldWriteNothing_WhenAPauseLandsFirst()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var record = await SeedRecordAsync(TenantStatus.Degraded);
        DunningWriteResult? moved = null;
        var pausing = new PostgresDunningStore(fixture.DataSource, Meanwhile(async () => moved = await MoveAsync(Writer(), record)));

        await BothAsync(pausing.SetPausedAsync(_tenant.Value, true));

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain(TakesTheTenantsRow);
        moved!.Outcome.Should().Be(DunningWriteOutcome.NotDue);
        var stored = await RecordOfAsync(record.InvoiceId);
        stored!.CurrentStage.Should().Be(TenantStatus.Degraded);
        stored.IsPaused.Should().BeTrue();
        (await StatusAsync()).Should().Be(TenantStatus.Degraded);
    }

    [Fact]
    public async Task MoveStageAsync_ShouldWriteNothing_WhenAPaymentLandsFirst()
    {
        await SeedTenantAsync(TenantStatus.Degraded);
        var record = await SeedRecordAsync(TenantStatus.Degraded);
        DunningWriteResult? moved = null;
        var paying = Writer(beforeRecordWritten: Meanwhile(async () => moved = await MoveAsync(Writer(), record)));

        await BothAsync(PayAsync(paying, record));

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain(TakesTheTenantsRow);
        moved.Should().Be(new DunningWriteResult(DunningWriteOutcome.NotDue, TenantStatus.Active, TenantStatus.Active));
        await InvoiceShouldBeAsync(record.InvoiceId, InvoiceStatus.Paid, PaymentStatus.Current);
        (await RecordOfAsync(record.InvoiceId))!.IsActive.Should().BeFalse();
        (await StatusAsync()).Should().Be(TenantStatus.Active);
    }

    [Fact]
    public async Task MoveStageAsync_ShouldDecideTheStatus_WhenAPaymentOfTheWorstInvoiceLandsFirst()
    {
        await SeedTenantAsync(TenantStatus.Suspended);
        var worst = await SeedRecordAsync(TenantStatus.Suspended);
        var lighter = await SeedRecordAsync(TenantStatus.Warning);
        DunningWriteResult? moved = null;
        var paying = Writer(beforeStatusWritten: Meanwhile(async () => moved = await Writer().MoveStageAsync(
            _tenant, lighter.DunningId, TenantStatus.Warning, TenantStatus.Degraded, null, At, default)));

        await BothAsync(PayAsync(paying, worst));

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain(TakesTheTenantsRow);
        moved.Should().Be(new DunningWriteResult(DunningWriteOutcome.Applied, TenantStatus.Warning, TenantStatus.Degraded));
        (await StatusAsync()).Should().Be(TenantStatus.Degraded, "it is the stage of the only record left open");
    }

    [Fact]
    public async Task OpenAsync_ShouldStoreOneRecord_WhenTwoSweepsMeetTheSameInvoice()
    {
        await SeedTenantAsync(TenantStatus.Active);
        await SeedInvoiceAsync(_overdue, PaymentStatus.Current);
        DunningWriteResult? second = null;
        var first = Writer(beforeRecordWritten: Meanwhile(async () => second = await OpenAsync(Writer())));

        await BothAsync(OpenAsync(first));

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain(TakesTheTenantsRow);
        second!.Outcome.Should().Be(DunningWriteOutcome.NotDue);
        (await CountRecordsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task OpenAsync_ShouldStoreNoRecord_WhenTwoSweepsMeetAnInvoiceOfAnUnknownTenant()
    {
        await SeedInvoiceAsync(_overdue, PaymentStatus.Current);
        DunningWriteResult? second = null;
        // With no row to hold, a unit that went on would let the other one through before its own first write.
        var first = await OpenAsync(Writer(beforeRecordWritten: async () => second = await OpenAsync(Writer())));
        second ??= await OpenAsync(Writer());

        using var scope = new AssertionScope();
        (await CountRecordsAsync()).Should().Be(0);
        first.Outcome.Should().Be(DunningWriteOutcome.TenantUnknown);
        second.Outcome.Should().Be(DunningWriteOutcome.TenantUnknown);
        await InvoiceShouldBeAsync(_overdue.Value, InvoiceStatus.Issued, PaymentStatus.Current);
    }

    [Fact]
    public async Task OpenAsync_ShouldStoreThePausedRecord_WhenAPauseOfTheOthersLandsFirst()
    {
        await SeedTenantAsync(TenantStatus.Warning);
        await SeedRecordAsync(TenantStatus.Warning);
        await SeedInvoiceAsync(_overdue, PaymentStatus.Current);
        var pausing = new PostgresDunningStore(fixture.DataSource, Meanwhile(() => OpenAsync(Writer())));

        await BothAsync(pausing.SetPausedAsync(_tenant.Value, true));

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain(TakesTheTenantsRow);
        (await RecordOfAsync(_overdue.Value))!.IsPaused.Should().BeTrue("every other open record is paused");
    }

    [Fact]
    public async Task SetPausedAsync_ShouldPauseTheNewRecordToo_WhenItLandsWhileTheRecordOpens()
    {
        await SeedTenantAsync(TenantStatus.Warning);
        await SeedRecordAsync(TenantStatus.Warning);
        await SeedInvoiceAsync(_overdue, PaymentStatus.Current);
        IReadOnlyList<DunningPauseChange> paused = [];
        var opening = Writer(beforeStatusWritten: Meanwhile(async () => paused = await _dunning.SetPausedAsync(_tenant.Value, true)));

        await BothAsync(OpenAsync(opening));

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain(TakesTheTenantsRow);
        paused.Should().HaveCount(2);
        (await RecordOfAsync(_overdue.Value))!.IsPaused.Should().BeTrue();
    }

    [Fact]
    public async Task OpenAsync_ShouldWriteNothing_WhenADeleteLandsFirst()
    {
        await SeedTenantAsync(TenantStatus.Active);
        await SeedInvoiceAsync(_overdue, PaymentStatus.Current);
        DunningWriteResult? opened = null;

        await DeleteAsync(Meanwhile(async () => opened = await OpenAsync(Writer())));

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain(TakesTheTenantsRow);
        opened!.Outcome.Should().Be(DunningWriteOutcome.TenantDeleted);
        (await CountRecordsAsync()).Should().Be(0);
        await InvoiceShouldBeAsync(_overdue.Value, InvoiceStatus.Void, PaymentStatus.WrittenOff);
        (await StatusAsync()).Should().Be(TenantStatus.Deleted);
    }

    [Fact]
    public async Task PayAsync_ShouldWriteNothing_WhenADeleteLandsFirst()
    {
        await SeedTenantAsync(TenantStatus.Suspended);
        var record = await SeedRecordAsync(TenantStatus.Suspended);
        DunningPaymentResult? paid = null;

        await DeleteAsync(Meanwhile(async () => paid = await PayAsync(Writer(), record)));

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain(TakesTheTenantsRow);
        paid!.Outcome.Should().Be(DunningWriteOutcome.TenantDeleted);
        await InvoiceShouldBeAsync(record.InvoiceId, InvoiceStatus.Void, PaymentStatus.WrittenOff);
        (await RecordOfAsync(record.InvoiceId))!.IsActive.Should().BeFalse();
        (await StatusAsync()).Should().Be(TenantStatus.Deleted);
    }

    [Fact]
    public async Task Delete_ShouldWaitAndThenCloseTheRecord_WhenItArrivesWhileTheRecordOpens()
    {
        await SeedTenantAsync(TenantStatus.Active);
        await SeedInvoiceAsync(_overdue, PaymentStatus.Current);
        var opening = Writer(beforeStatusWritten: Meanwhile(async () =>
        {
            await _tenants.UpdateStatusAsync(_tenant.Value, TenantStatus.Deleted);
            await SettleAsync();
        }));

        var opened = OpenAsync(opening);
        await BothAsync(opened);

        using var scope = new AssertionScope();
        _secondWaitedOn.Should().Contain("UPDATE tenants SET status");
        (await opened).Should().Be(new DunningWriteResult(DunningWriteOutcome.Applied, TenantStatus.Active, TenantStatus.Warning));
        (await RecordOfAsync(_overdue.Value))!.IsActive.Should().BeFalse();
        await InvoiceShouldBeAsync(_overdue.Value, InvoiceStatus.Void, PaymentStatus.WrittenOff);
        (await StatusAsync()).Should().Be(TenantStatus.Deleted);
    }

    /// <summary>A hook for the first writer: starts the second and returns when it has finished or waits for a lock.</summary>
    private Func<Task> Meanwhile(Func<Task> second) => async () =>
    {
        _second = Task.Run(second);
        var deadline = DateTime.UtcNow + Patience;
        while (!_second.IsCompleted && DateTime.UtcNow < deadline)
        {
            await using var cmd = fixture.DataSource.CreateCommand(
                "SELECT query FROM pg_stat_activity WHERE backend_type = 'client backend' AND cardinality(pg_blocking_pids(pid)) > 0");
            if (await cmd.ExecuteScalarAsync() is string query)
            {
                _secondWaitedOn = query;
                return;
            }

            await Task.Delay(50); // fence-allow: LOOP-DRIVER — bounded poll until pg_stat_activity shows the second writer waiting for a lock
        }

        if (!_second.IsCompleted)
            throw new TimeoutException("The second writer neither finished nor waited for a lock.");
    };

    private async Task BothAsync(Task first)
    {
        await first.WaitAsync(Patience * 2);
        _second.Should().NotBeNull("the first writer reached its hook");
        await _second!.WaitAsync(Patience);
    }

    /// <summary>The delete route's status write, held open for <paramref name="meanwhile"/>, and then its settlement.</summary>
    private async Task DeleteAsync(Func<Task> meanwhile)
    {
        await using (var conn = await fixture.DataSource.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using var cmd = new NpgsqlCommand(PostgresTenantStore.UpdateStatusSql, conn, tx);
            PostgresTenantStore.AddUpdateStatusParameters(cmd.Parameters, _tenant.Value, TenantStatus.Deleted);
            (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
            await meanwhile();
            await tx.CommitAsync();
        }

        await BothAsync(Task.CompletedTask);
        await SettleAsync();
    }

    private Task SettleAsync() =>
        BillingRows.SettleAsync(new PostgresTenantBillingSettlementWriter(fixture.DataSource), _tenant, At);

    private PostgresTenantDunningWriter Writer(Func<Task>? beforeRecordWritten = null, Func<Task>? beforeStatusWritten = null) =>
        new(fixture.DataSource, beforeRecordWritten, beforeStatusWritten);

    // Each opening brings a record of its own, as two sweeps would.
    private Task<DunningWriteResult> OpenAsync(PostgresTenantDunningWriter writer) =>
        writer.OpenAsync(NewRecord(_overdue, TenantStatus.Warning), default);

    private Task<DunningWriteResult> MoveAsync(PostgresTenantDunningWriter writer, DunningRecord record) => writer.MoveStageAsync(
        _tenant, record.DunningId, TenantStatus.Degraded, TenantStatus.Suspended, PaymentStatus.Delinquent, At, default);

    private Task<DunningPaymentResult> PayAsync(PostgresTenantDunningWriter writer, DunningRecord record) =>
        writer.PayAsync(_tenant, EntityId.From(record.InvoiceId), At, isPartnerCustomer: false, default);

    private ValueTask SeedTenantAsync(TenantStatus status) => _tenants.UpsertAsync(BillingRows.Tenant(_tenant, status));

    private Task SeedInvoiceAsync(EntityId id, PaymentStatus payment) => _invoices.SaveAsync(
        BillingRows.Invoice(_tenant, InvoiceStatus.Issued, payment, id, dueDate: BillingRows.T0), default);

    private async Task<DunningRecord> SeedRecordAsync(TenantStatus stage)
    {
        var record = NewRecord(EntityId.New(), stage);
        await SeedInvoiceAsync(EntityId.From(record.InvoiceId), PaymentStatus.Overdue);
        await _dunning.UpsertAsync(record);
        return record;
    }

    private DunningRecord NewRecord(EntityId invoice, TenantStatus stage) => new()
    {
        DunningId = EntityId.New().Value,
        TenantId = _tenant.Value,
        InvoiceId = invoice.Value,
        CurrentStage = stage,
        StartedAt = BillingRows.T0,
    };

    private Task<DunningRecord?> RecordOfAsync(string invoiceId) => _dunning.GetByInvoiceAsync(invoiceId);

    private async Task<TenantStatus?> StatusAsync() => (await _tenants.GetAsync(_tenant.Value))?.Status;

    private async Task InvoiceShouldBeAsync(string invoiceId, InvoiceStatus status, PaymentStatus payment)
    {
        var invoice = (await _invoices.GetByIdAsync(_tenant, EntityId.From(invoiceId), default))!;
        (invoice.Status, invoice.PaymentStatus).Should().Be((status, payment));
    }

    private async Task<long> CountRecordsAsync()
    {
        await using var cmd = fixture.DataSource.CreateCommand("SELECT COUNT(*) FROM dunning_records WHERE invoice_id = @InvoiceId");
        cmd.Parameters.Add(new NpgsqlParameter("InvoiceId", _overdue.Value));
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
