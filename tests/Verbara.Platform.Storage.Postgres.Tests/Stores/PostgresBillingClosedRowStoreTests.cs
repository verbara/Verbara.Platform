using Verbara.Platform.Billing;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary><see cref="BillingClosedRowStoreContract"/> against the Postgres stores on a real Postgres.</summary>
[Collection("BillingSettlement")]
[Trait("Category", "Integration")]
public sealed class PostgresBillingClosedRowStoreTests(BillingSettlementFixture fixture) : BillingClosedRowStoreContract
{
    protected override IInvoiceStore Invoices => new PostgresInvoiceStore(fixture.DataSource);

    protected override IDunningStore Dunning => new PostgresDunningStore(fixture.DataSource);
}
