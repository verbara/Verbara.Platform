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
