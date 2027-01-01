using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Storage.TestSupport;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary><see cref="TenantBillingSettlementWriterContract"/> against <see cref="InMemoryTenantBillingSettlementWriter"/>.</summary>
public sealed class InMemoryTenantBillingSettlementWriterTests : TenantBillingSettlementWriterContract
{
    private readonly InMemoryInvoiceStore _invoices = new();
    private readonly InMemoryDunningStore _dunning = new();
    private readonly InMemoryAuditStore _audit = new();

    protected override IInvoiceStore Invoices => _invoices;

    protected override IDunningStore Dunning => _dunning;

    protected override IAuditStore Audit => _audit;

    protected override ITenantBillingSettlementWriter NewWriter(Action<AuditEntry>? beforeEntryWritten = null) =>
        new InMemoryTenantBillingSettlementWriter(_invoices, _dunning, _audit, beforeEntryWritten);

    [Fact]
    public async Task SettleAsyncAndSetPausedAsync_ShouldWaitForTheGate_WhenAnotherWriterOfTheRecordsHoldsIt()
    {
        var billing = await SeedAsync();
        await _dunning.Gate.WaitAsync();

        var pause = _dunning.SetPausedAsync(billing.Tenant.Value, false);
        var settlement = SettleAsync(NewWriter(), billing.Tenant);

        pause.IsCompleted.Should().BeFalse();
        settlement.IsCompleted.Should().BeFalse();
        await ShouldBeUntouchedAsync(billing);

        _dunning.Gate.Release();
        await Task.WhenAll(pause, settlement).WaitAsync(TimeSpan.FromSeconds(30));
        (await _dunning.GetActiveAsync(billing.Tenant.Value)).Should().BeNull("the settlement closed it");
        _dunning.Gate.CurrentCount.Should().Be(1, "each lets the gate go");
    }

    [Fact]
    public async Task SettleAsync_ShouldLetTheGateGo_WhenItFails()
    {
        var billing = await SeedAsync();

        var act = () => SettleAsync(NewWriter(_ => throw new IOException("the audit store is down")), billing.Tenant);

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
        var invoice = BillingRows.Invoice(tenant, InvoiceStatus.Draft);
        var record = BillingRows.Record(tenant, invoice.InvoiceId);
        await provider.GetRequiredService<IInvoiceStore>().SaveAsync(invoice, default);
        await provider.GetRequiredService<IDunningStore>().UpsertAsync(record, default);

        await SettleAsync(provider.GetRequiredService<ITenantBillingSettlementWriter>(), tenant);

        (await provider.GetRequiredService<IInvoiceStore>().GetByIdAsync(tenant, invoice.InvoiceId, default))!
            .Status.Should().Be(InvoiceStatus.Void);
        (await provider.GetRequiredService<IDunningStore>().GetActiveAsync(tenant.Value)).Should().BeNull();
        (await provider.GetRequiredService<IAuditStore>().SearchAsync(tenant, new AuditQuery(), default)).TotalCount.Should().Be(2);
    }
}
