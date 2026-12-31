using Verbara.Platform.Billing;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary><see cref="TenantDunningWriterContract"/> against <see cref="PostgresTenantDunningWriter"/> on a real Postgres.</summary>
[Collection("BillingSettlement")]
[Trait("Category", "Integration")]
public sealed class PostgresTenantDunningWriterTests(BillingSettlementFixture fixture) : TenantDunningWriterContract
{
    protected override IInvoiceStore Invoices => new PostgresInvoiceStore(fixture.DataSource);

    protected override IDunningStore Dunning => new PostgresDunningStore(fixture.DataSource);

    protected override ITenantStore Tenants => new PostgresTenantStore(fixture.DataSource);

    protected override ITenantBillingSettlementWriter Settlement => new PostgresTenantBillingSettlementWriter(fixture.DataSource);

    protected override ITenantDunningWriter NewWriter(Func<Task>? beforeRecordWritten = null, Func<Task>? beforeStatusWritten = null) =>
        new PostgresTenantDunningWriter(fixture.DataSource, beforeRecordWritten, beforeStatusWritten);
}
