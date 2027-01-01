using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary><see cref="TenantDunningWriterContract"/> against <see cref="InMemoryTenantDunningWriter"/>.</summary>
public sealed class InMemoryTenantDunningWriterTests : TenantDunningWriterContract
{
    private readonly InMemoryInvoiceStore _invoices = new();
    private readonly InMemoryDunningStore _dunning = new();
    private readonly InMemoryTenantStore _tenants = new();

    protected override IInvoiceStore Invoices => _invoices;

    protected override IDunningStore Dunning => _dunning;

    protected override ITenantStore Tenants => _tenants;

    protected override ITenantBillingSettlementWriter Settlement =>
        new InMemoryTenantBillingSettlementWriter(_invoices, _dunning, new InMemoryAuditStore());

    protected override ITenantDunningWriter NewWriter(Func<Task>? beforeRecordWritten = null, Func<Task>? beforeStatusWritten = null) =>
        new InMemoryTenantDunningWriter(_invoices, _dunning, _tenants, beforeRecordWritten, beforeStatusWritten);

    [Fact]
    public async Task SetPausedAsync_ShouldWaitForTheUnit_WhenAPaymentHoldsTheGate()
    {
        var tenant = BillingRows.NewTenant();
        var (paid, other) = (EntityId.New(), EntityId.New());
        await _tenants.UpsertAsync(BillingRows.Tenant(tenant, TenantStatus.Suspended));
        foreach (var id in new[] { paid, other })
        {
            await _invoices.SaveAsync(BillingRows.Invoice(tenant, InvoiceStatus.Issued, PaymentStatus.Overdue, id), default);
            await _dunning.UpsertAsync(BillingRows.Record(tenant, id));
        }

        Task<IReadOnlyList<DunningPauseChange>>? resume = null;
        var writer = NewWriter(beforeStatusWritten: () =>
        {
            resume = _dunning.SetPausedAsync(tenant.Value, false);
            resume.IsCompleted.Should().BeFalse();
            return Task.CompletedTask;
        });

        await writer.PayAsync(tenant, paid, BillingRows.T0, isPartnerCustomer: false, default);

        (await resume!.WaitAsync(TimeSpan.FromSeconds(30))).Should().ContainSingle("the payment closed the other one")
            .Which.Record.InvoiceId.Should().Be(other.Value);
        _dunning.Gate.CurrentCount.Should().Be(1, "each lets the gate go");
    }

    [Fact]
    public async Task PayAsync_ShouldLetTheGateGo_WhenItFails()
    {
        var tenant = BillingRows.NewTenant();
        var id = EntityId.New();
        await _invoices.SaveAsync(BillingRows.Invoice(tenant, InvoiceStatus.Issued, id: id), default);

        var act = () => NewWriter(() => throw new IOException("no write")).PayAsync(tenant, id, BillingRows.T0, false, default);

        await act.Should().ThrowAsync<IOException>();
        _dunning.Gate.CurrentCount.Should().Be(1);
    }

    [Fact]
    public async Task AddInMemoryStorage_ShouldGiveTheWriterTheStoresBehindTheInterfaces_WhenTheHostIsComposed()
    {
        var services = new ServiceCollection();
        services.AddInMemoryStorage();
        using var provider = services.BuildServiceProvider();
        var tenant = BillingRows.NewTenant();
        var id = EntityId.New();
        await provider.GetRequiredService<ITenantStore>().UpsertAsync(BillingRows.Tenant(tenant, TenantStatus.Active));
        await provider.GetRequiredService<IInvoiceStore>().SaveAsync(BillingRows.Invoice(tenant, InvoiceStatus.Issued, id: id), default);

        await provider.GetRequiredService<ITenantDunningWriter>().OpenAsync(
            new DunningRecord
            {
                DunningId = "d", TenantId = tenant.Value, InvoiceId = id.Value, CurrentStage = TenantStatus.Warning, StartedAt = BillingRows.T0,
            },
            default);

        (await provider.GetRequiredService<IDunningStore>().GetActiveAsync(tenant.Value))!.DunningId.Should().Be("d");
        (await provider.GetRequiredService<ITenantStore>().GetAsync(tenant.Value))!.Status.Should().Be(TenantStatus.Warning);
    }
}
