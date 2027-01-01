using Microsoft.Extensions.Logging;
using Npgsql;
using Verbara.Platform.Billing;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// <see cref="DunningSweepContract"/> over a real Postgres. A cycle reads every tenant, so each test starts without the
/// billing rows of the tests that share the database.
/// </summary>
[Collection("BillingSettlement")]
[Trait("Category", "Integration")]
public sealed class PostgresDunningSweepTests(BillingSettlementFixture fixture) : DunningSweepContract, IAsyncLifetime
{
    protected override IInvoiceStore Invoices => new PostgresInvoiceStore(fixture.DataSource);

    protected override IDunningStore Dunning => new PostgresDunningStore(fixture.DataSource);

    protected override ITenantStore Tenants => new PostgresTenantStore(fixture.DataSource);

    protected override ITenantBillingSettlementWriter Settlement => new PostgresTenantBillingSettlementWriter(fixture.DataSource);

    protected override ITenantDunningWriter NewWriter(Func<Task>? beforeStatusWritten = null) =>
        new PostgresTenantDunningWriter(fixture.DataSource, beforeRecordWritten: null, beforeStatusWritten);

    public async Task InitializeAsync()
    {
        await using var clear = fixture.DataSource.CreateCommand("DELETE FROM dunning_records; DELETE FROM invoices");
        await clear.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Only here: with two records the lookup of an invoice's record throws on Postgres.
    [Fact]
    public async Task ProcessDunningCycle_ShouldGoOnWithEveryOtherInvoiceAndRecord_WhenAnInvoiceHasTwoRecords()
    {
        var (pair, other) = (BillingRows.NewTenant().Value, BillingRows.NewTenant().Value);
        await SeedTenantAsync(TenantStatus.Warning, pair);
        await SeedTenantAsync(TenantStatus.Active);
        await SeedTenantAsync(TenantStatus.Warning, other);
        // The list is ordered by period, the latest first.
        var twice = await SeedInvoiceAsync(overdueDays: 2, PaymentStatus.Overdue, pair, periodStart: BillingRows.T0);
        await SeedRecordAsync(TenantStatus.Warning, overdueDays: 2, tenant: pair, invoice: twice);
        await SeedRecordAsync(TenantStatus.Warning, overdueDays: 2, tenant: pair, invoice: twice);
        var overdue = await SeedInvoiceAsync(overdueDays: 1);
        var due = await SeedRecordAsync(TenantStatus.Warning, overdueDays: 8, tenant: other);
        (await Invoices.ListByStatusAsync(InvoiceStatus.Issued))[0].InvoiceId.Should().Be(twice, "the sweep reaches it first");

        var warnings = await SweepAndReadLogAsync(LogLevel.Warning, twice.Value);

        (await Dunning.GetByInvoiceAsync(overdue.Value))!.CurrentStage.Should().Be(TenantStatus.Warning);
        (await Dunning.GetByInvoiceAsync(due.Value))!.CurrentStage.Should().Be(TenantStatus.Degraded);
        (await Dunning.ListActiveAsync()).Count(r => r.InvoiceId == twice.Value).Should().Be(2);
        warnings.Should().ContainSingle();
    }
}
