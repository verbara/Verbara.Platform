using Verbara.Platform.Billing;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary><see cref="DunningSweepContract"/> over the in-memory storage.</summary>
public sealed class InMemoryDunningSweepTests : DunningSweepContract
{
    private readonly InMemoryInvoiceStore _invoices = new();
    private readonly InMemoryDunningStore _dunning = new();
    private readonly InMemoryTenantStore _tenants = new();

    protected override IInvoiceStore Invoices => _invoices;

    protected override IDunningStore Dunning => _dunning;

    protected override ITenantStore Tenants => _tenants;

    protected override ITenantBillingSettlementWriter Settlement =>
        new InMemoryTenantBillingSettlementWriter(_invoices, _dunning, new InMemoryAuditStore());

    protected override ITenantDunningWriter NewWriter(Func<Task>? beforeStatusWritten = null) =>
        new InMemoryTenantDunningWriter(_invoices, _dunning, _tenants, beforeRecordWritten: null, beforeStatusWritten);
}
