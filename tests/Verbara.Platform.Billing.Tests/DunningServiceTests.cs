using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Billing.Tests;

/// <summary>
/// The dunning sweep over the real in-memory stores. Every tenant a test names is stored, and each test reads the state
/// the cycle left, not the calls it made.
/// </summary>
public class DunningServiceTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 4, 7, 12, 0, 0, TimeSpan.Zero);

    private const string Partner = "p1";
    private const string PartnerCustomer = "pc1";
    private const string DirectCustomer = "dc1";

    [Fact]
    public async Task ProcessDunningCycle_ShouldCreateDunningRecord_WhenInvoiceOverdue()
    {
        using var host = await Host.CreateAsync();
        var invoice = await host.SeedInvoiceAsync(DirectCustomer, overdueDays: 3);

        await host.SweepAsync();

        var record = await host.RecordOfAsync(invoice);
        record.Should().NotBeNull();
        record!.TenantId.Should().Be(DirectCustomer);
        record.CurrentStage.Should().Be(TenantStatus.Warning);
        record.StartedAt.Should().Be(invoice.DueDate!.Value);
        record.IsActive.Should().BeTrue();
        record.IsPaused.Should().BeFalse();
        (await host.StoredAsync(invoice)).PaymentStatus.Should().Be(PaymentStatus.Overdue);
        (await host.StatusAsync(DirectCustomer)).Should().Be(TenantStatus.Warning);
    }

    [Theory]
    [InlineData(TenantStatus.Warning, 8, TenantStatus.Degraded, PaymentStatus.Overdue)]             // past DegradedDays
    [InlineData(TenantStatus.Degraded, 15, TenantStatus.Suspended, PaymentStatus.Delinquent)]       // past SuspendedDays
    [InlineData(TenantStatus.Suspended, 31, TenantStatus.PendingDeletion, PaymentStatus.WrittenOff)] // past PendingDeletionDays
    public async Task ProcessDunningCycle_ShouldMoveTheRecordItsInvoiceAndTheTenant_WhenTheNextThresholdIsPassed(
        TenantStatus stage, int ageInDays, TenantStatus nextStage, PaymentStatus nextPayment)
    {
        using var host = await Host.CreateAsync();
        var (invoice, _) = await host.SeedDunningAsync(DirectCustomer, stage, ageInDays);

        await host.SweepAsync();

        var record = await host.RecordOfAsync(invoice);
        record!.CurrentStage.Should().Be(nextStage);
        record.EscalatedAt.Should().Be(FixedNow);
        (await host.StoredAsync(invoice)).PaymentStatus.Should().Be(nextPayment);
        (await host.StatusAsync(DirectCustomer)).Should().Be(nextStage);
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldSkipPausedRecords()
    {
        using var host = await Host.CreateAsync();
        var (invoice, record) = await host.SeedDunningAsync(DirectCustomer, TenantStatus.Warning, ageInDays: 10, isPaused: true);

        await host.SweepAsync();

        await host.ShouldBeUnchangedAsync(invoice, record, TenantStatus.Warning);
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldNotBlockOnSingleTenantFailure()
    {
        // The first status write fails, whichever tenant the sweep reaches first.
        using var host = await Host.CreateAsync(failFirstStatusWrite: true);
        await host.SeedTenantAsync("dc2", TenantType.Customer, "platform");
        await host.SeedDunningAsync(DirectCustomer, TenantStatus.Warning, ageInDays: 8);
        await host.SeedDunningAsync("dc2", TenantStatus.Warning, ageInDays: 8);

        await host.SweepAsync();

        new[] { await host.StatusAsync(DirectCustomer), await host.StatusAsync("dc2") }
            .Should().BeEquivalentTo([TenantStatus.Warning, TenantStatus.Degraded], "the other tenant still moves");
    }

    // ─── partner-channel-pilot-fixes D16: the sweep never runs dunning on a Partner's Customer ─────

    [Fact]
    public async Task ProcessDunningCycle_ShouldNotOpenDunning_WhenOverdueInvoiceBelongsToPartnerCustomer()
    {
        using var host = await Host.CreateAsync();
        var invoice = await host.SeedInvoiceAsync(PartnerCustomer, overdueDays: 3);

        await host.SweepAsync();

        await host.ShouldBeUnchangedAsync(invoice, record: null, TenantStatus.Active);
    }

    [Theory]
    [InlineData(TenantStatus.Warning, 8)]     // past DegradedDays
    [InlineData(TenantStatus.Degraded, 15)]   // past SuspendedDays
    [InlineData(TenantStatus.Suspended, 31)]  // past PendingDeletionDays
    public async Task ProcessDunningCycle_ShouldNotEscalate_WhenRecordBelongsToPartnerCustomer(TenantStatus stage, int ageInDays)
    {
        using var host = await Host.CreateAsync();
        var (invoice, record) = await host.SeedDunningAsync(PartnerCustomer, stage, ageInDays);

        await host.SweepAsync();

        await host.ShouldBeUnchangedAsync(invoice, record, stage);
        await host.Handler.DidNotReceive().OnTenantSuspendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldRunTheSuspensionHandlers_WhenRecordBelongsToDirectCustomer()
    {
        using var host = await Host.CreateAsync();
        await host.SeedDunningAsync(DirectCustomer, TenantStatus.Degraded, ageInDays: 15);

        await host.SweepAsync();

        (await host.StatusAsync(DirectCustomer)).Should().Be(TenantStatus.Suspended);
        await host.Handler.Received(1).OnTenantSuspendedAsync(DirectCustomer, Arg.Any<CancellationToken>());
    }

    // ─── deleted-tenant-stays-deleted (design D4, task 2.6): the sweep leaves a deleted tenant alone ─────

    [Fact]
    public async Task ProcessDunningCycle_ShouldNotOpenDunning_WhenOverdueInvoiceBelongsToDeletedTenant()
    {
        using var host = await Host.CreateAsync();
        var invoice = await host.SeedInvoiceAsync(DirectCustomer, overdueDays: 3);
        await host.SetStatusAsync(DirectCustomer, TenantStatus.Deleted);

        await host.SweepAsync();

        await host.ShouldBeUnchangedAsync(invoice, record: null, TenantStatus.Deleted);
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldNotEscalate_WhenRecordBelongsToTenantDeletedLater()
    {
        using var host = await Host.CreateAsync();
        var (invoice, record) = await host.SeedDunningAsync(DirectCustomer, TenantStatus.Warning, ageInDays: 15);
        await host.SetStatusAsync(DirectCustomer, TenantStatus.Deleted);

        await host.SweepAsync();

        await host.ShouldBeUnchangedAsync(invoice, record, TenantStatus.Deleted);
        await host.Handler.DidNotReceive().OnTenantSuspendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ─── tenant-delete-settles-billing (task 2.4): a sweep that read before the delete changes no closed row ─────
    // The stored tenant stays live, as for a cycle that cached it before the delete: the skip of a deleted tenant does
    // not apply, and only the billing rows themselves say that they are closed.

    [Fact]
    public async Task ProcessDunningCycle_ShouldLeaveTheRowsClosed_WhenTheyAreSettledDuringTheEscalation()
    {
        var billing = new CrossedBilling(DirectCustomer, FixedNow, SettleAfter.ActiveRecordList);
        using var host = await Host.CreateAsync(billing);
        var (invoice, record) = await host.SeedDunningAsync(DirectCustomer, TenantStatus.Degraded, ageInDays: 15);

        await host.SweepAsync();

        billing.Settled.Should().BeTrue("the settlement crossed the sweep");
        var stored = await host.RecordOfAsync(invoice);
        stored!.IsActive.Should().BeFalse();
        stored.ResolvedAt.Should().Be(FixedNow);
        stored.CurrentStage.Should().Be(record.CurrentStage, "it was closed before the sweep reached it");
        (await host.StatusAsync(DirectCustomer)).Should().Be(TenantStatus.Degraded);
        await host.Handler.DidNotReceive().OnTenantSuspendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await ShouldBeWrittenOffAsync(host, invoice);
    }

    [Fact]
    public async Task ProcessDunningCycle_ShouldLeaveTheInvoiceWrittenOff_WhenItIsVoidedAfterTheSweepListedItAsOverdue()
    {
        var billing = new CrossedBilling(DirectCustomer, FixedNow, SettleAfter.InvoiceList);
        using var host = await Host.CreateAsync(billing);
        var invoice = await host.SeedInvoiceAsync(DirectCustomer, overdueDays: 3);

        await host.SweepAsync();

        billing.Settled.Should().BeTrue("the settlement crossed the sweep");
        (await host.RecordOfAsync(invoice)).Should().BeNull("a void invoice enters no dunning");
        (await host.StatusAsync(DirectCustomer)).Should().Be(TenantStatus.Active);
        await ShouldBeWrittenOffAsync(host, invoice);
    }

    private static async Task ShouldBeWrittenOffAsync(Host host, Invoice seeded)
    {
        seeded.Status = InvoiceStatus.Void;
        seeded.PaymentStatus = PaymentStatus.WrittenOff;
        (await host.StoredAsync(seeded)).Should().BeEquivalentTo(seeded);
    }

    /// <summary>
    /// The sweep with the in-memory storage as a host composes it, and four stored tenants: the Platform tenant, a
    /// Partner, that Partner's Customer and a direct Customer.
    /// </summary>
    private sealed class Host : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly DunningService _service;

        private Host(CrossedBilling? billing, bool failFirstStatusWrite)
        {
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(FixedNow);
            var services = new ServiceCollection();
            services.AddInMemoryStorage();
            services.AddSingleton(clock);
            services.AddSingleton(Handler);
            services.AddSingleton<ITenantLifecycleDispatcher, EveryHandlerDispatcher>();
            if (failFirstStatusWrite)
                services.AddSingleton<ITenantStore>(new FirstStatusWriteFails(new InMemoryTenantStore()));
            if (billing is not null)
            {
                services.AddSingleton(billing.InvoiceStore);
                services.AddSingleton(billing.DunningStore);
                services.AddSingleton<IInvoiceStore>(billing);
                services.AddSingleton<IDunningStore>(billing);
            }

            _provider = services.BuildServiceProvider();
            _service = new DunningService(
                _provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<DunningService>.Instance,
                Options.Create(new DunningConfig()));
        }

        public ITenantLifecycleHandler Handler { get; } = Substitute.For<ITenantLifecycleHandler>();

        private ITenantStore Tenants => _provider.GetRequiredService<ITenantStore>();

        // The stores themselves, so that a test's own reads and writes never trigger a CrossedBilling settlement.
        private InMemoryInvoiceStore Invoices => _provider.GetRequiredService<InMemoryInvoiceStore>();

        private InMemoryDunningStore Dunning => _provider.GetRequiredService<InMemoryDunningStore>();

        public static async Task<Host> CreateAsync(CrossedBilling? billing = null, bool failFirstStatusWrite = false)
        {
            var host = new Host(billing, failFirstStatusWrite);
            await host.SeedTenantAsync("platform", TenantType.Platform, null);
            await host.SeedTenantAsync(Partner, TenantType.Partner, "platform");
            await host.SeedTenantAsync(PartnerCustomer, TenantType.Customer, Partner);
            await host.SeedTenantAsync(DirectCustomer, TenantType.Customer, "platform");
            return host;
        }

        public Task SweepAsync() => _service.ProcessDunningCycleAsync(CancellationToken.None);

        public ValueTask SeedTenantAsync(
            string id, TenantType type, string? parent, TenantStatus status = TenantStatus.Active) => Tenants.UpsertAsync(new Tenant
            {
                TenantId = id,
                Name = id,
                Status = status,
                Type = type,
                ParentTenantId = parent,
            });

        /// <summary>Writes the stored tenant's status without going through <see cref="ITenantStore.UpdateStatusAsync"/>.</summary>
        public async Task SetStatusAsync(string id, TenantStatus status)
        {
            var tenant = (await Tenants.GetAsync(id))!;
            await SeedTenantAsync(id, tenant.Type, tenant.ParentTenantId, status);
        }

        /// <summary>An <c>Issued</c> invoice that is <paramref name="overdueDays"/> past its due date.</summary>
        public async Task<Invoice> SeedInvoiceAsync(
            string tenant, int overdueDays, PaymentStatus payment = PaymentStatus.Current)
        {
            var invoice = new Invoice
            {
                InvoiceId = EntityId.New(),
                TenantId = new TenantId(tenant),
                PeriodStart = FixedNow.AddMonths(-1),
                PeriodEnd = FixedNow,
                Currency = "USD",
                LineItems = [],
                Subtotal = 100m,
                Total = 100m,
                GeneratedAt = FixedNow.AddDays(-35),
                IssuedAt = FixedNow.AddDays(-32),
                DueDate = FixedNow.AddDays(-overdueDays),
                Status = InvoiceStatus.Issued,
                PaymentStatus = payment,
            };
            await Invoices.SaveAsync(invoice, default);
            return invoice;
        }

        /// <summary>An overdue invoice with its open record at <paramref name="stage"/>, and its tenant at that status.</summary>
        public async Task<(Invoice Invoice, DunningRecord Record)> SeedDunningAsync(
            string tenant, TenantStatus stage, int ageInDays, bool isPaused = false)
        {
            var invoice = await SeedInvoiceAsync(
                tenant, ageInDays, stage == TenantStatus.Suspended ? PaymentStatus.Delinquent : PaymentStatus.Overdue);
            var record = new DunningRecord
            {
                DunningId = EntityId.New().Value,
                TenantId = tenant,
                InvoiceId = invoice.InvoiceId.Value,
                CurrentStage = stage,
                StartedAt = invoice.DueDate!.Value,
                IsPaused = isPaused,
            };
            await Dunning.UpsertAsync(record);
            await SetStatusAsync(tenant, stage);
            return (invoice, record);
        }

        public async Task<Invoice> StoredAsync(Invoice seeded) =>
            (await Invoices.GetByIdAsync(seeded.TenantId, seeded.InvoiceId, default))!;

        public Task<DunningRecord?> RecordOfAsync(Invoice invoice) => Dunning.GetByInvoiceAsync(invoice.InvoiceId.Value);

        public async Task<TenantStatus> StatusAsync(string tenant) => (await Tenants.GetAsync(tenant))!.Status;

        public async Task ShouldBeUnchangedAsync(Invoice invoice, DunningRecord? record, TenantStatus status)
        {
            (await StoredAsync(invoice)).Should().BeEquivalentTo(invoice);
            (await RecordOfAsync(invoice)).Should().BeEquivalentTo(record);
            (await StatusAsync(invoice.TenantId.Value)).Should().Be(status);
        }

        public void Dispose()
        {
            _service.Dispose();
            _provider.Dispose();
        }
    }

    private sealed class FirstStatusWriteFails(InMemoryTenantStore inner) : ITenantStore
    {
        private bool _failed;

        public ValueTask UpdateStatusAsync(string tenantId, TenantStatus status, CancellationToken cancellationToken = default)
        {
            if (_failed)
                return inner.UpdateStatusAsync(tenantId, status, cancellationToken);
            _failed = true;
            return ValueTask.FromException(new InvalidOperationException("store error"));
        }

        public ValueTask<Tenant?> GetAsync(string tenantId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<Tenant>> GetAllActiveAsync(CancellationToken cancellationToken = default) =>
            inner.GetAllActiveAsync(cancellationToken);

        public ValueTask UpsertAsync(Tenant tenant, CancellationToken cancellationToken = default) =>
            inner.UpsertAsync(tenant, cancellationToken);

        public ValueTask<Tenant?> GetHostTenantAsync(CancellationToken cancellationToken = default) =>
            inner.GetHostTenantAsync(cancellationToken);

        public ValueTask<IReadOnlyList<Tenant>> GetChildrenAsync(string parentTenantId, CancellationToken cancellationToken = default) =>
            inner.GetChildrenAsync(parentTenantId, cancellationToken);
    }
}

/// <summary>
/// The dispatch DunningService calls (realtime-objects-stay-in-their-tenant, design D3), reduced to what these tests
/// observe: every registered handler, each failure swallowed. The Api's dispatcher and its flagged path are tested in
/// Verbara.Platform.Api.Tests.
/// </summary>
internal sealed class EveryHandlerDispatcher(IEnumerable<ITenantLifecycleHandler> handlers) : ITenantLifecycleDispatcher
{
    public async ValueTask CreatedAsync(Tenant tenant, CancellationToken ct)
    {
        foreach (var h in handlers)
            await Run(() => h.OnTenantCreatedAsync(tenant, ct));
    }

    public async ValueTask SuspendedAsync(string tenantId, CancellationToken ct)
    {
        foreach (var h in handlers)
            await Run(() => h.OnTenantSuspendedAsync(tenantId, ct));
    }

    public async ValueTask DeletedAsync(string tenantId, CancellationToken ct)
    {
        foreach (var h in handlers)
            await Run(() => h.OnTenantDeletedAsync(tenantId, ct));
    }

    private static async ValueTask Run(Func<ValueTask> call)
    {
        try
        {
            await call();
        }
        catch (InvalidOperationException)
        {
            // A handler that throws is the case under test: the next handler still runs.
        }
    }
}
