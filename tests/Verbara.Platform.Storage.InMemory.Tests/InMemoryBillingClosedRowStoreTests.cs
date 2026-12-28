using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.TestSupport;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary>
/// <see cref="BillingClosedRowStoreContract"/> against the in-memory stores, plus what only they need: they hold their
/// own copies, without which the guard has nothing to compare a stale write with (design D4).
/// </summary>
public sealed class InMemoryBillingClosedRowStoreTests : BillingClosedRowStoreContract
{
    protected override IInvoiceStore Invoices { get; } = new InMemoryInvoiceStore();

    protected override IDunningStore Dunning { get; } = new InMemoryDunningStore();

    [Fact]
    public async Task InvoiceStore_ShouldKeepItsOwnCopy_WhenTheCallerChangesASavedOrReadInvoice()
    {
        var tenant = BillingRows.NewTenant();
        var saved = BillingRows.Invoice(tenant, InvoiceStatus.Draft);
        await Invoices.SaveAsync(saved, default);

        saved.Status = InvoiceStatus.Paid;
        (await Invoices.GetByIdAsync(tenant, saved.InvoiceId, default))!.Status = InvoiceStatus.Paid;
        (await Invoices.ListAsync(tenant, 1, 10, default)).Single().Status = InvoiceStatus.Paid;
        foreach (var listed in await Invoices.ListByStatusAsync(InvoiceStatus.Draft))
            listed.Status = InvoiceStatus.Paid;

        (await Invoices.GetByIdAsync(tenant, saved.InvoiceId, default))!.Status.Should().Be(InvoiceStatus.Draft);
    }

    [Fact]
    public async Task DunningStore_ShouldKeepItsOwnCopy_WhenTheCallerChangesASavedOrReadRecord()
    {
        var tenant = BillingRows.NewTenant();
        var saved = BillingRows.Record(tenant, EntityId.New());
        await Dunning.UpsertAsync(saved, default);

        saved.IsActive = false;
        foreach (var read in new[]
        {
            await Dunning.GetActiveAsync(tenant.Value),
            await Dunning.GetByInvoiceAsync(saved.InvoiceId),
            (await Dunning.ListActiveAsync()).SingleOrDefault(),
        })
        {
            read.Should().NotBeNull("the stored record is still active");
            read!.IsActive = false;
        }

        (await Dunning.GetActiveAsync(tenant.Value)).Should().NotBeNull("no caller wrote the change");
    }
}
