using Npgsql;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// <see cref="TenantBillingSettlementWriterContract"/> against <see cref="PostgresTenantBillingSettlementWriter"/> on a
/// real Postgres, plus what only Postgres has: an audit insert the database itself refuses.
/// </summary>
[Collection("BillingSettlement")]
[Trait("Category", "Integration")]
public sealed class PostgresTenantBillingSettlementWriterTests(BillingSettlementFixture fixture) : TenantBillingSettlementWriterContract
{
    protected override IInvoiceStore Invoices => new PostgresInvoiceStore(fixture.DataSource);

    protected override IDunningStore Dunning => new PostgresDunningStore(fixture.DataSource);

    protected override IAuditStore Audit => new PostgresAuditStore(fixture.DataSource);

    protected override ITenantBillingSettlementWriter NewWriter(Action<AuditEntry>? beforeEntryWritten = null) =>
        new PostgresTenantBillingSettlementWriter(fixture.DataSource, beforeEntryWritten);

    [Fact]
    public async Task SettleAsync_ShouldPersistNothingThenSettleOnRetry_WhenTheLastEntryIdIsTaken()
    {
        var billing = await SeedAsync();
        var other = BillingRows.NewTenant();
        var taken = EntityId.New();
        await Audit.SaveAsync(Entry(other, "billing.invoice.voided", "i-other", "Draft/Current", taken), default);
        var invoiceEntries = 0;

        var act = () => NewWriter().SettleAsync(
            billing.Tenant,
            true,
            ClosedAt,
            r => DunningEntry(billing.Tenant, r),
            i => InvoiceEntry(billing.Tenant, i, ++invoiceEntries == EntriesPerSettlement - 1 ? taken : null),
            default);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        await ShouldBeUntouchedAsync(billing);
        (await TrailAsync(other)).Should().ContainSingle();

        await SettleAsync(NewWriter(), billing.Tenant);
        await ShouldBeSettledAsync(billing);
    }
}
