using System.Net;
using System.Text.Json;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>
/// tenant-status-follows-the-worst-overdue-invoice task 2.4 (spec <c>tenant-lifecycle</c>): a payment through the real route
/// on a real, migrated Postgres closes its record and leaves the tenant at the stage of its worst open one.
/// </summary>
[Collection(PaymentLiveDbGroup.Name)]
public sealed class PayInvoiceLiveDbTests(PaymentLiveDbHost host)
{
    private const string TenantDeletedBody = """{"error":"tenant-deleted"}""";

    [Fact]
    public async Task PayInvoice_ShouldLeaveTheTenantSuspended_WhenTheLighterOfTwoIsPaid()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Suspended);
        var worst = await host.SeedOverdueAsync(acme, TenantStatus.Suspended);
        var lighter = await host.SeedOverdueAsync(acme, TenantStatus.Warning);

        await PayOkAsync(acme, lighter);

        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Suspended);
        await host.ShouldBePaidAsync(acme, lighter);
        await ShouldStillBeOwedAsync(acme, worst);
        (await host.PaidEntriesAsync(acme)).Should().Equal(("Overdue Issued Suspended", "Current Paid Suspended"));
    }

    [Fact]
    public async Task PayInvoice_ShouldMoveTheTenantToTheNextStageAndRunNoHandler_WhenTheWorstOfTwoIsPaid()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Suspended);
        var worst = await host.SeedOverdueAsync(acme, TenantStatus.Suspended);
        var lighter = await host.SeedOverdueAsync(acme, TenantStatus.Warning);

        await PayOkAsync(acme, worst);

        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Warning);
        await host.ShouldBePaidAsync(acme, worst);
        await ShouldStillBeOwedAsync(acme, lighter);
        (await host.PaidEntriesAsync(acme)).Should().Equal(("Overdue Issued Suspended", "Current Paid Warning"));
        host.Lifecycle.CallbacksFor(acme).Should().Be(0);
    }

    [Theory]
    [InlineData(TenantStatus.Warning)]
    [InlineData(TenantStatus.Suspended)]
    public async Task PayInvoice_ShouldMakeTheTenantActive_WhenTheLastOverdueInvoiceIsPaid(TenantStatus stage)
    {
        var acme = await host.SeedTenantAsync(stage);
        var last = await host.SeedOverdueAsync(acme, stage);

        await PayOkAsync(acme, last);

        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Active);
        await host.ShouldBePaidAsync(acme, last);
        (await host.PaidEntriesAsync(acme)).Should().Equal(($"Overdue Issued {stage}", "Current Paid Active"));
        host.Lifecycle.CallbacksFor(acme).Should().Be(0);
    }

    [Fact]
    public async Task PayInvoice_ShouldLeaveTheTenantSuspended_WhenTheRecordLeftAtThatStageIsPaused()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Suspended);
        await host.SeedOverdueAsync(acme, TenantStatus.Suspended, isPaused: true);
        var lighter = await host.SeedOverdueAsync(acme, TenantStatus.Warning);

        await PayOkAsync(acme, lighter);

        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task PayInvoice_ShouldLeaveTheTenantSuspended_WhenItWasSuspendedByHandAndAnotherInvoiceIsOverdue()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Suspended);
        var worst = await host.SeedOverdueAsync(acme, TenantStatus.Degraded);
        await host.SeedOverdueAsync(acme, TenantStatus.Warning);

        await PayOkAsync(acme, worst);

        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task PayInvoice_ShouldChangeNoStatus_WhenTheInvoiceIsPaidAgain()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Warning);
        var invoice = await host.SeedOverdueAsync(acme, TenantStatus.Warning);
        await PayOkAsync(acme, invoice);
        await host.Get<ITenantStore>().UpdateStatusAsync(acme, TenantStatus.Suspended);
        var closed = await host.RecordAsync(invoice);

        await PayOkAsync(acme, invoice);

        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Suspended, "an administrator suspended it after the payment");
        (await host.InvoiceAsync(acme, invoice)).Status.Should().Be(InvoiceStatus.Paid);
        (await host.RecordAsync(invoice)).Should().BeEquivalentTo(closed);
        (await host.PaidEntriesAsync(acme)).Should().Equal(
            ("Overdue Issued Warning", "Current Paid Active"), ("Current Paid Suspended", "Current Paid Suspended"));
    }

    [Fact]
    public async Task PayInvoice_ShouldMakeAPartnersCustomerActive_WhenItHasAnotherOldRecord()
    {
        var partner = await host.SeedTenantAsync(TenantStatus.Active, TenantType.Partner);
        var customer = await host.SeedTenantAsync(TenantStatus.Suspended, parent: partner);
        var paid = await host.SeedOverdueAsync(customer, TenantStatus.Suspended);
        var other = await host.SeedOverdueAsync(customer, TenantStatus.Suspended);

        await PayOkAsync(customer, paid);

        (await host.StatusAsync(customer)).Should().Be(TenantStatus.Active);
        await host.ShouldBePaidAsync(customer, paid);
        await ShouldStillBeOwedAsync(customer, other);
        (await host.PaidEntriesAsync(customer)).Should().Equal(("Overdue Issued Suspended", "Current Paid Active"));
    }

    [Fact]
    public async Task PayInvoice_ShouldCloseTheRecordAndStoreNoTenant_WhenTheTenantIsNotStored()
    {
        var ghost = $"ghost-{Guid.NewGuid():N}";
        var invoice = await host.SeedOverdueAsync(ghost, TenantStatus.Degraded);

        await PayOkAsync(ghost, invoice);

        await host.ShouldBePaidAsync(ghost, invoice);
        (await host.StatusAsync(ghost)).Should().BeNull();
        (await host.PaidEntriesAsync(ghost)).Should().Equal(("Overdue Issued unknown", "Current Paid unknown"));
    }

    [Fact]
    public async Task PayInvoice_ShouldAnswer409AndChangeNothing_WhenTheTenantIsDeleted()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Deleted);
        var invoice = await host.SeedOverdueAsync(acme, TenantStatus.Suspended);

        var answer = await host.PayAsync(acme, invoice);

        answer.Should().Be((HttpStatusCode.Conflict, TenantDeletedBody));
        await ShouldStillBeOwedAsync(acme, invoice);
        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Deleted);
        (await host.PaidEntriesAsync(acme)).Should().BeEmpty();
    }

    [Fact]
    public async Task PayInvoice_ShouldAnswer409AndLeaveItSettled_WhenADeleteLandsAfterTheRouteReadTheTenant()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Suspended);
        var invoice = await host.SeedOverdueAsync(acme, TenantStatus.Suspended);
        var deleted = false;
        host.AfterNextReadOf(acme, async () =>
        {
            await host.DeleteTenantAsync(acme);
            deleted = true;
        });

        var answer = await host.PayAsync(acme, invoice);

        deleted.Should().BeTrue("the delete landed inside the payment's request");
        answer.Should().Be((HttpStatusCode.Conflict, TenantDeletedBody));
        (await host.InvoiceAsync(acme, invoice)).Status.Should().Be(InvoiceStatus.Void);
        (await host.RecordAsync(invoice)).IsActive.Should().BeFalse();
        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Deleted);
        (await host.PaidEntriesAsync(acme)).Should().BeEmpty();
    }

    [Fact]
    public async Task PayInvoice_ShouldPersistNothingAndFinishOnTheNextPayment_WhenTheStatusCannotBeWritten()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Suspended);
        var invoice = await host.SeedOverdueAsync(acme, TenantStatus.Suspended);

        await host.WhileItsStatusCannotBeWrittenAsync(acme, async () =>
            (await host.PayAsync(acme, invoice)).Status.Should().Be(HttpStatusCode.InternalServerError));

        await ShouldStillBeOwedAsync(acme, invoice);
        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Suspended);
        (await host.PaidEntriesAsync(acme)).Should().BeEmpty();

        await PayOkAsync(acme, invoice);

        await host.ShouldBePaidAsync(acme, invoice);
        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Active);
    }

    [Fact]
    public async Task PayInvoice_ShouldFinishAndWriteItsEntry_WhenTheCallerLeavesWhileItRuns()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Suspended);
        var invoice = await host.SeedOverdueAsync(acme, TenantStatus.Suspended);

        (await host.PayAndLeaveAsync(acme, invoice)).Should().BeTrue("the request ended when its payment started");

        await host.ShouldBePaidAsync(acme, invoice);
        (await host.StatusAsync(acme)).Should().Be(TenantStatus.Active);
        (await host.PaidEntriesAsync(acme)).Should().ContainSingle();
    }

    [Fact]
    public async Task GetDunning_ShouldAnswerPaused_WhenARecordOpensWhileEveryOtherOneIsPaused()
    {
        var acme = await host.SeedTenantAsync(TenantStatus.Warning);
        await host.SeedOverdueAsync(acme, TenantStatus.Warning, isPaused: true);
        await host.SeedOverdueAsync(acme, TenantStatus.Warning, isPaused: true);
        var third = await host.SeedInvoiceAsync(acme);

        var opened = await host.Get<ITenantDunningWriter>().OpenAsync(
            new DunningRecord
            {
                DunningId = $"dunning-{third}",
                TenantId = acme,
                InvoiceId = third,
                CurrentStage = TenantStatus.Warning,
                StartedAt = DateTimeOffset.UtcNow,
                IsActive = true,
            },
            CancellationToken.None);

        opened.Outcome.Should().Be(DunningWriteOutcome.Applied);
        using var response = await host.Admin.GetAsync(new Uri($"/api/v1/management/tenants/{acme}/dunning", UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("isPaused").GetBoolean().Should().BeTrue("the route answers a running record first, if there is one");
    }

    private async Task PayOkAsync(string tenant, string invoice)
    {
        var (status, body) = await host.PayAsync(tenant, invoice);
        status.Should().Be(HttpStatusCode.OK, body);
    }

    private async Task ShouldStillBeOwedAsync(string tenant, string invoice)
    {
        var stored = await host.InvoiceAsync(tenant, invoice);
        stored.Status.Should().Be(InvoiceStatus.Issued);
        stored.PaymentStatus.Should().Be(PaymentStatus.Overdue);
        stored.PaidAt.Should().BeNull();
        var record = await host.RecordAsync(invoice);
        record.IsActive.Should().BeTrue();
        record.ResolvedAt.Should().BeNull();
    }
}
