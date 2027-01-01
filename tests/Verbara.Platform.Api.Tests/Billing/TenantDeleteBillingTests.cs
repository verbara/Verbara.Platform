using System.Net;
using System.Text.Json;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>
/// tenant-delete-settles-billing tasks 2.1 and 2.3 (design D1, D2, D5, D6): <c>DELETE /management/tenants/{id}</c>
/// voids the tenant's open invoices, closes its active dunning records and audits each closure; a refused delete of a
/// live tenant does none of it; deleting again finishes what is open; a settled invoice is not paid.
/// </summary>
public sealed class TenantDeleteBillingTests(TenantDeleteBillingHost host) : IClassFixture<TenantDeleteBillingHost>
{
    private const string TenantDeleted = "tenant.deleted";
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    // ─── Deleting a tenant voids its open invoices ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteTenant_ShouldVoidOnlyItsOpenInvoices_WhenItHasOpenAndClosedOnes()
    {
        var acme = await SeedTenantAsync("acme");
        var other = await SeedTenantAsync("other");
        var draft = await SeedInvoiceAsync(acme, InvoiceStatus.Draft);
        var issued = await SeedInvoiceAsync(acme, InvoiceStatus.Issued);
        var paid = await SeedInvoiceAsync(acme, InvoiceStatus.Paid);
        var voided = await SeedInvoiceAsync(acme, InvoiceStatus.Void, PaymentStatus.Overdue);
        var others = await SeedInvoiceAsync(other, InvoiceStatus.Issued, PaymentStatus.Overdue);

        await DeleteAsync(acme, HttpStatusCode.NoContent);

        (await StatusAsync(acme)).Should().Be(TenantStatus.Deleted);
        await AssertInvoiceAsync(draft, InvoiceStatus.Void, PaymentStatus.Current);
        await AssertInvoiceAsync(issued, InvoiceStatus.Void, PaymentStatus.WrittenOff);
        await AssertUnchangedAsync(paid);
        await AssertUnchangedAsync(voided);
        await AssertUnchangedAsync(others);
    }

    [Fact]
    public async Task DeleteTenant_ShouldVoidWithoutAWriteOff_WhenTheTenantIsAPartnersCustomer()
    {
        var reseller = await SeedTenantAsync("reseller", TenantType.Partner);
        var acme = await SeedTenantAsync("acme", parent: reseller);
        var issued = await SeedInvoiceAsync(acme, InvoiceStatus.Issued, PaymentStatus.Overdue);
        var revenue = new PartnerRevenueRecord
        {
            RevenueId = EntityId.New(),
            PartnerTenantId = new TenantId(reseller),
            CustomerTenantId = new TenantId(acme),
            InvoiceId = issued.InvoiceId,
            GrossAmount = 7m,
            PlatformCost = 5m,
            PartnerMargin = 2m,
            PeriodStart = T0.AddMonths(-1),
            PeriodEnd = T0,
            CreatedAt = T0,
        };
        await Get<IPartnerRevenueStore>().UpsertAsync(revenue);

        await DeleteAsync(acme, HttpStatusCode.NoContent);

        await AssertInvoiceAsync(issued, InvoiceStatus.Void, PaymentStatus.Overdue);
        (await Get<IPartnerRevenueStore>().ListAsync(new TenantId(reseller), null, null))
            .Should().ContainSingle().Which.Should().BeEquivalentTo(revenue);
        var entry = (await EntriesAsync(acme, BillingAuditEventTypes.InvoiceVoided)).Should().ContainSingle().Subject;
        entry.Metadata.Should().Contain("partner_customer", "true");
        entry.Changes!.After!.Value.GetRawText().Should().Be("""{"status":"Void","paymentStatus":"Overdue"}""");
    }

    // ─── Deleting a tenant closes its dunning records ────────────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteTenant_ShouldCloseItsActiveRecord_WhenDunningIsOpen()
    {
        var acme = await SeedTenantAsync("acme");
        var other = await SeedTenantAsync("other");
        var record = await SeedRecordAsync(acme, EntityId.New());
        var others = await SeedRecordAsync(other, EntityId.New());
        var before = DateTimeOffset.UtcNow;

        await DeleteAsync(acme, HttpStatusCode.NoContent);

        var closed = await RecordAsync(record);
        closed.Should().BeEquivalentTo(record, o => o.Excluding(r => r.IsActive).Excluding(r => r.ResolvedAt),
            "the stage and the pause flag stay");
        closed.IsActive.Should().BeFalse();
        closed.ResolvedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow);
        (await RecordAsync(others)).Should().BeEquivalentTo(others);
        using var dunning = await host.Client.GetAsync($"/api/v1/management/tenants/{acme}/dunning");
        dunning.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ─── A refused delete leaves billing unchanged (controls: green before and after this change) ────────────────

    [Fact]
    public async Task DeleteTenant_ShouldLeaveBillingUnchanged_WhenALiveTenantOwnsAgents()
    {
        var acme = await SeedTenantAsync("acme");
        await SeedAgentAsync(acme);
        var (invoice, record) = await SeedOpenBillingAsync(acme);

        var body = await DeleteAsync(acme, HttpStatusCode.Conflict);

        body.Should().Contain("https://verbara.platform/errors/tenant-owns-agents");
        (await StatusAsync(acme)).Should().Be(TenantStatus.Active);
        await AssertOpenAsync(acme, invoice, record);
    }

    [Fact]
    public async Task DeleteTenant_ShouldLeaveBillingUnchanged_WhenALivePartnerHasAnActiveCustomer()
    {
        var reseller = await SeedTenantAsync("reseller", TenantType.Partner);
        await SeedTenantAsync("acme", parent: reseller);
        var (invoice, record) = await SeedOpenBillingAsync(reseller);

        await DeleteAsync(reseller, HttpStatusCode.BadRequest);

        (await StatusAsync(reseller)).Should().Be(TenantStatus.Active);
        await AssertOpenAsync(reseller, invoice, record);
    }

    [Fact]
    public async Task DeleteTenant_ShouldLeaveBillingUnchanged_WhenItIsThePlatformTenant()
    {
        var (invoice, record) = await SeedOpenBillingAsync(PlatformAdminApiFactory.HostTenantId);

        await DeleteAsync(PlatformAdminApiFactory.HostTenantId, HttpStatusCode.BadRequest);

        await AssertOpenAsync(PlatformAdminApiFactory.HostTenantId, invoice, record);
    }

    [Fact]
    public async Task DeleteTenant_ShouldLeaveBillingUnchanged_WhenTheIdIsUnknown()
    {
        var unknown = Unique("unknown");
        var (invoice, record) = await SeedOpenBillingAsync(unknown);

        await DeleteAsync(unknown, HttpStatusCode.NotFound);

        await AssertOpenAsync(unknown, invoice, record);
    }

    // ─── A tenant is deleted after its children ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(TenantStatus.Active)]
    [InlineData(TenantStatus.Warning)]
    [InlineData(TenantStatus.Degraded)]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.PendingDeletion)]
    public async Task DeleteTenant_ShouldSayItHasChildrenAndChangeNothing_WhenACustomerIsNotDeleted(TenantStatus child)
    {
        var reseller = await SeedTenantAsync("reseller", TenantType.Partner);
        var acme = await SeedTenantAsync("acme", parent: reseller, status: child);
        var (invoice, record) = await SeedOpenBillingAsync(reseller);

        using var response = await host.Client.DeleteAsync($"/api/v1/management/tenants/{reseller}");
        var body = await response.Content.ReadAsStringAsync();

        using var scope = new AssertionScope();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        ProblemField(body, "title").Should().Be("tenant-has-children");
        ProblemField(body, "detail").Should().Contain("Delete them first");
        (await StatusAsync(reseller)).Should().Be(TenantStatus.Active);
        (await StatusAsync(acme)).Should().Be(child);
        await AssertUnchangedAsync(invoice);
        (await RecordAsync(record)).Should().BeEquivalentTo(record);
        host.Recorder.CallbacksFor(reseller).Should().Be(0, "no lifecycle handler runs");
        (await EntriesAsync(reseller, action: null)).Select(e => e.Action).Should().BeEmpty("nothing happened to audit");
    }

    [Fact]
    public async Task DeleteTenant_ShouldDelete_WhenItsOnlyCustomerIsDeleted()
    {
        var reseller = await SeedTenantAsync("reseller", TenantType.Partner);
        await SeedTenantAsync("acme", parent: reseller, status: TenantStatus.Deleted);

        await DeleteAsync(reseller, HttpStatusCode.NoContent);

        (await StatusAsync(reseller)).Should().Be(TenantStatus.Deleted);
        await AssertDeletesRecordedAsync(reseller, 1);
    }

    [Fact]
    public async Task DeleteTenant_ShouldNameTheAgentsFirst_WhenATenantOwnsAgentsAndHasACustomer()
    {
        var reseller = await SeedTenantAsync("reseller", TenantType.Partner);
        await SeedTenantAsync("acme", parent: reseller, status: TenantStatus.Suspended);
        await SeedAgentAsync(reseller);

        var body = await DeleteAsync(reseller, HttpStatusCode.Conflict);

        ProblemField(body, "type").Should().Be("https://verbara.platform/errors/tenant-owns-agents");
        (await StatusAsync(reseller)).Should().Be(TenantStatus.Active);
    }

    [Fact]
    public async Task DeleteTenant_ShouldDeleteBoth_WhenTheCustomerIsDeletedBeforeItsPartner()
    {
        var reseller = await SeedTenantAsync("reseller", TenantType.Partner);
        var acme = await SeedTenantAsync("acme", parent: reseller, status: TenantStatus.Suspended);

        await DeleteAsync(acme, HttpStatusCode.NoContent);
        await DeleteAsync(reseller, HttpStatusCode.NoContent);

        (await StatusAsync(acme)).Should().Be(TenantStatus.Deleted);
        (await StatusAsync(reseller)).Should().Be(TenantStatus.Deleted);
    }

    // ─── Deleting again settles what is still open ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteTenant_ShouldSettleOnceAndRunHandlersEachTime_WhenTheTenantIsAlreadyDeleted()
    {
        var acme = await SeedTenantAsync("acme", status: TenantStatus.Deleted);
        var (invoice, record) = await SeedOpenBillingAsync(acme);

        await DeleteAsync(acme, HttpStatusCode.NoContent);

        await AssertSettledAsync(acme, invoice, record);
        await AssertDeletesRecordedAsync(acme, 1);
        var closedInvoice = await InvoiceAsync(invoice);
        var closedRecord = await RecordAsync(record);

        await DeleteAsync(acme, HttpStatusCode.NoContent);

        (await InvoiceAsync(invoice)).Should().BeEquivalentTo(closedInvoice);
        (await RecordAsync(record)).Should().BeEquivalentTo(closedRecord);
        await AssertSettledAsync(acme, invoice, record);
        await AssertDeletesRecordedAsync(acme, 2);
    }

    [Fact]
    public async Task DeleteTenant_ShouldFinishOnTheNextDelete_WhenTheSettlementFailed()
    {
        var acme = await SeedTenantAsync("acme");
        var (invoice, record) = await SeedOpenBillingAsync(acme);
        host.Faults.FailNextSettlement();

        await DeleteAsync(acme, HttpStatusCode.InternalServerError);

        (await StatusAsync(acme)).Should().Be(TenantStatus.Deleted);
        await AssertOpenAsync(acme, invoice, record);
        await AssertDeletesRecordedAsync(acme, 0);

        await DeleteAsync(acme, HttpStatusCode.NoContent);

        await AssertSettledAsync(acme, invoice, record);
        await AssertDeletesRecordedAsync(acme, 1);
    }

    [Fact]
    public async Task DeleteTenant_ShouldSettle_WhenADeletedPartnerHasAnActiveCustomer()
    {
        var reseller = await SeedTenantAsync("reseller", TenantType.Partner, status: TenantStatus.Deleted);
        var acme = await SeedTenantAsync("acme", parent: reseller);
        var (invoice, record) = await SeedOpenBillingAsync(reseller);

        await DeleteAsync(reseller, HttpStatusCode.NoContent);

        await AssertSettledAsync(reseller, invoice, record);
        await AssertDeletesRecordedAsync(reseller, 1);
        (await StatusAsync(acme)).Should().Be(TenantStatus.Active);
    }

    [Fact]
    public async Task DeleteTenant_ShouldSettle_WhenADeletedPartnerHasASuspendedCustomer()
    {
        var reseller = await SeedTenantAsync("reseller", TenantType.Partner, status: TenantStatus.Deleted);
        var acme = await SeedTenantAsync("acme", parent: reseller, status: TenantStatus.Suspended);
        var (invoice, record) = await SeedOpenBillingAsync(reseller);

        await DeleteAsync(reseller, HttpStatusCode.NoContent);

        await AssertSettledAsync(reseller, invoice, record);
        await AssertDeletesRecordedAsync(reseller, 1);
        (await StatusAsync(acme)).Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task DeleteTenant_ShouldSettleThenRefuse_WhenADeletedTenantOwnsAgents()
    {
        var acme = await SeedTenantAsync("acme", status: TenantStatus.Deleted);
        var agentId = await SeedAgentAsync(acme);
        var (invoice, record) = await SeedOpenBillingAsync(acme);

        var body = await DeleteAsync(acme, HttpStatusCode.Conflict);

        body.Should().Contain("https://verbara.platform/errors/tenant-owns-agents");
        (await Get<IAgentStore>().GetByIdAsync(new TenantId(acme), agentId, CancellationToken.None)).Should().NotBeNull();
        (await StatusAsync(acme)).Should().Be(TenantStatus.Deleted);
        await AssertSettledAsync(acme, invoice, record);
        await AssertDeletesRecordedAsync(acme, 0);
    }

    // ─── Each closure is audited, together with its row ──────────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteTenant_ShouldWriteOneEntryPerClosure_WhenItClosesInvoicesAndARecord()
    {
        var acme = await SeedTenantAsync("acme");
        var draft = await SeedInvoiceAsync(acme, InvoiceStatus.Draft);
        var (issued, record) = await SeedOpenBillingAsync(acme);
        await SeedInvoiceAsync(acme, InvoiceStatus.Paid);

        await DeleteAsync(acme, HttpStatusCode.NoContent);

        var all = await EntriesAsync(acme, action: null);
        all.Select(e => e.Action).Should().BeEquivalentTo(
            BillingAuditEventTypes.InvoiceVoided, BillingAuditEventTypes.InvoiceVoided,
            BillingAuditEventTypes.DunningClosed, TenantDeleted);

        var draftEntry = all.Should().ContainSingle(e => e.TargetId == draft.InvoiceId.Value).Subject;
        AssertChanges(draftEntry,
            """{"status":"Draft","paymentStatus":"Current"}""", """{"status":"Void","paymentStatus":"Current"}""");
        var issuedEntry = all.Should().ContainSingle(e => e.TargetId == issued.InvoiceId.Value).Subject;
        AssertChanges(issuedEntry,
            """{"status":"Issued","paymentStatus":"Overdue"}""", """{"status":"Void","paymentStatus":"WrittenOff"}""");
        var dunningEntry = all.Should().ContainSingle(e => e.Action == BillingAuditEventTypes.DunningClosed).Subject;
        AssertChanges(dunningEntry,
            """{"isActive":true,"currentStage":"Suspended"}""", """{"isActive":false,"currentStage":"Suspended"}""");

        draftEntry.TargetType.Should().Be("invoice");
        issuedEntry.TargetType.Should().Be("invoice");
        dunningEntry.TargetType.Should().Be("tenant");
        dunningEntry.TargetId.Should().Be(acme);

        var caller = new Dictionary<string, string>
        {
            ["ip"] = TenantDeleteBillingHost.CallerIp,
            ["endpoint"] = $"/api/v1/management/tenants/{acme}",
        };
        var deleted = all.Single(e => e.Action == TenantDeleted);
        deleted.ActorId.Should().Be(TenantDeleteBillingHost.ActorId);
        deleted.Metadata.Should().BeEquivalentTo(caller);

        caller["reason"] = "tenant_deleted";
        draftEntry.Metadata.Should().BeEquivalentTo(caller, "a direct Customer is not marked as a Partner's");
        issuedEntry.Metadata.Should().BeEquivalentTo(caller);
        caller["dunning_id"] = record.DunningId;
        dunningEntry.Metadata.Should().BeEquivalentTo(caller);

        var closedAt = (await RecordAsync(record)).ResolvedAt;
        foreach (var entry in new[] { draftEntry, issuedEntry, dunningEntry })
        {
            entry.ActorId.Should().Be(TenantDeleteBillingHost.ActorId);
            entry.ActorType.Should().Be(deleted.ActorType);
            entry.Category.Should().Be("billing");
            entry.Severity.Should().Be("warning");
            entry.OccurredAt.Should().Be(closedAt!.Value);
            entry.RetainUntil.Should().BeNull();
            DefaultAuditService.VerifyIntegrity(entry).Should().BeTrue();
        }
    }

    [Fact]
    public async Task DeleteTenant_ShouldCloseNothing_WhenAnEntryCannotBeWritten()
    {
        var acme = await SeedTenantAsync("acme");
        var (invoice, record) = await SeedOpenBillingAsync(acme);
        host.Faults.FailNextEntry(BillingAuditEventTypes.InvoiceVoided);

        await DeleteAsync(acme, HttpStatusCode.InternalServerError);

        (await StatusAsync(acme)).Should().Be(TenantStatus.Deleted);
        await AssertOpenAsync(acme, invoice, record);
        await AssertDeletesRecordedAsync(acme, 0);

        await DeleteAsync(acme, HttpStatusCode.NoContent);

        await AssertSettledAsync(acme, invoice, record);
    }

    [Fact]
    public async Task DeleteTenant_ShouldFinishTheSettlement_WhenTheRequestIsCancelledInsideTheStatusWrite()
    {
        var acme = await SeedTenantAsync("acme");
        var (invoice, record) = await SeedOpenBillingAsync(acme);
        using var source = new CancellationTokenSource();
        host.Faults.RequestToken = source;
        try
        {
            // What the request answers after the settlement is not this test's: its client is gone.
            using var response = await host.Client.DeleteAsync($"/api/v1/management/tenants/{acme}");
        }
        finally
        {
            host.Faults.RequestToken = null;
        }

        host.Faults.CancelledInsideStatusWrite.Should().BeTrue("the route's own token was cancelled");
        await AssertSettledAsync(acme, invoice, record);
    }

    [Fact]
    public async Task DeleteTenant_ShouldFinishTheSettlement_WhenTheTenantIsAlreadyDeletedAndTheRequestIsCancelledInsideIt()
    {
        var acme = await SeedTenantAsync("acme", status: TenantStatus.Deleted);
        var (invoice, record) = await SeedOpenBillingAsync(acme);
        using var source = new CancellationTokenSource();
        host.Faults.RequestToken = source;
        try
        {
            using var response = await host.Client.DeleteAsync($"/api/v1/management/tenants/{acme}");
        }
        finally
        {
            host.Faults.RequestToken = null;
        }

        source.IsCancellationRequested.Should().BeTrue("the settlement was reached");
        await AssertSettledAsync(acme, invoice, record);
    }

    // ─── A deleted tenant's invoice is not paid (task 2.3) ───────────────────────────────────────────────────────

    [Fact]
    public async Task PayInvoice_ShouldAnswer409AndLeaveItSettled_WhenTheDeleteVoidedIt()
    {
        var acme = await SeedTenantAsync("acme");
        var (invoice, record) = await SeedOpenBillingAsync(acme);
        await DeleteAsync(acme, HttpStatusCode.NoContent);
        var closed = await RecordAsync(record);

        using var response = await host.Client.PostAsync(
            $"/api/v1/management/invoices/{invoice.InvoiceId.Value}/pay?tenantId={acme}", content: null);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Be("""{"error":"tenant-deleted"}""");
        await AssertSettledAsync(acme, invoice, record);
        (await RecordAsync(record)).Should().BeEquivalentTo(closed, "the refused payment does not move the close time");
        (await StatusAsync(acme)).Should().Be(TenantStatus.Deleted);
        (await EntriesAsync(acme, BillingAuditEventTypes.InvoicePaid)).Should().BeEmpty();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────────────────────────────────────────

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid().ToString("N")[..8]}";

    private T Get<T>() where T : notnull => host.Services.GetRequiredService<T>();

    private async Task<string> SeedTenantAsync(
        string prefix,
        TenantType type = TenantType.Customer,
        string parent = PlatformAdminApiFactory.HostTenantId,
        TenantStatus status = TenantStatus.Active)
    {
        var id = Unique(prefix);
        await Get<ITenantStore>().UpsertAsync(new Tenant
        {
            TenantId = id,
            Name = id,
            Status = status,
            Type = type,
            ParentTenantId = parent,
            CreatedAt = T0,
            UpdatedAt = T0,
        });
        return id;
    }

    private async Task<EntityId> SeedAgentAsync(string tenant)
    {
        var agentId = EntityId.New();
        await Get<IAgentStore>().SaveAsync(new Agent
        {
            AgentId = agentId,
            TenantId = new TenantId(tenant),
            UserId = EntityId.New(),
            DisplayName = "Owned",
            State = AgentState.Offline,
            CreatedAt = T0,
        }, CancellationToken.None);
        return agentId;
    }

    /// <summary>An <c>Issued</c>, <c>Overdue</c> invoice under an active, paused record at stage <c>Suspended</c>.</summary>
    private async Task<(Invoice Invoice, DunningRecord Record)> SeedOpenBillingAsync(string tenant)
    {
        var invoice = await SeedInvoiceAsync(tenant, InvoiceStatus.Issued, PaymentStatus.Overdue);
        return (invoice, await SeedRecordAsync(tenant, invoice.InvoiceId));
    }

    private async Task<Invoice> SeedInvoiceAsync(string tenant, InvoiceStatus status, PaymentStatus payment = PaymentStatus.Current)
    {
        var invoice = new Invoice
        {
            InvoiceId = EntityId.New(),
            TenantId = new TenantId(tenant),
            PeriodStart = T0.AddMonths(-1),
            PeriodEnd = T0,
            Currency = "USD",
            LineItems = [],
            Subtotal = 7m,
            Total = 7m,
            Status = status,
            GeneratedAt = T0,
            IssuedAt = status is InvoiceStatus.Issued or InvoiceStatus.Paid ? T0.AddDays(1) : null,
            PaidAt = status == InvoiceStatus.Paid ? T0.AddDays(2) : null,
            PaymentStatus = payment,
            DueDate = status == InvoiceStatus.Issued ? T0.AddDays(31) : null,
        };
        await Get<IInvoiceStore>().SaveAsync(invoice, CancellationToken.None);
        return invoice;
    }

    private async Task<DunningRecord> SeedRecordAsync(string tenant, EntityId invoiceId)
    {
        var record = new DunningRecord
        {
            DunningId = Guid.NewGuid().ToString("N"),
            TenantId = tenant,
            InvoiceId = invoiceId.Value,
            CurrentStage = TenantStatus.Suspended,
            StartedAt = T0,
            EscalatedAt = T0.AddDays(3),
            IsPaused = true,
            IsActive = true,
        };
        await Get<IDunningStore>().UpsertAsync(record);
        return record;
    }

    private async Task<string> DeleteAsync(string tenant, HttpStatusCode expected)
    {
        using var response = await host.Client.DeleteAsync($"/api/v1/management/tenants/{tenant}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, body);
        return body;
    }

    private async Task<TenantStatus> StatusAsync(string tenant) => (await Get<ITenantStore>().GetAsync(tenant))!.Status;

    private async Task<Invoice> InvoiceAsync(Invoice seeded) =>
        (await Get<IInvoiceStore>().GetByIdAsync(seeded.TenantId, seeded.InvoiceId, CancellationToken.None))!;

    private async Task<DunningRecord> RecordAsync(DunningRecord seeded) =>
        (await Get<IDunningStore>().GetByInvoiceAsync(seeded.InvoiceId))!;

    private async Task<IReadOnlyList<AuditEntry>> EntriesAsync(string tenant, string? action) =>
        (await Get<IAuditStore>().SearchAsync(new TenantId(tenant), new AuditQuery(Action: action), CancellationToken.None)).Items;

    /// <summary>A text field of a problem body, or null when the answer carries none (a 204 has no body).</summary>
    private static string? ProblemField(string body, string name)
    {
        if (body.Length == 0)
            return null;
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    private static void AssertChanges(AuditEntry entry, string before, string after)
    {
        entry.Changes!.Before!.Value.GetRawText().Should().Be(before);
        entry.Changes.After!.Value.GetRawText().Should().Be(after);
    }

    private async Task AssertUnchangedAsync(Invoice seeded) => (await InvoiceAsync(seeded)).Should().BeEquivalentTo(seeded);

    private async Task AssertInvoiceAsync(Invoice seeded, InvoiceStatus status, PaymentStatus payment)
    {
        var stored = await InvoiceAsync(seeded);
        stored.Status.Should().Be(status);
        stored.PaymentStatus.Should().Be(payment);
        stored.Should().BeEquivalentTo(seeded, o => o.Excluding(i => i.Status).Excluding(i => i.PaymentStatus));
    }

    private async Task AssertOpenAsync(string tenant, Invoice invoice, DunningRecord record)
    {
        await AssertUnchangedAsync(invoice);
        (await RecordAsync(record)).Should().BeEquivalentTo(record);
        (await EntriesAsync(tenant, BillingAuditEventTypes.InvoiceVoided)).Should().BeEmpty();
        (await EntriesAsync(tenant, BillingAuditEventTypes.DunningClosed)).Should().BeEmpty();
    }

    /// <summary>A direct tenant's <see cref="SeedOpenBillingAsync"/> rows are closed, each with exactly one entry.</summary>
    private async Task AssertSettledAsync(string tenant, Invoice invoice, DunningRecord record)
    {
        await AssertInvoiceAsync(invoice, InvoiceStatus.Void, PaymentStatus.WrittenOff);
        var closed = await RecordAsync(record);
        closed.IsActive.Should().BeFalse();
        closed.ResolvedAt.Should().NotBeNull();
        (await EntriesAsync(tenant, BillingAuditEventTypes.InvoiceVoided)).Should().ContainSingle();
        (await EntriesAsync(tenant, BillingAuditEventTypes.DunningClosed)).Should().ContainSingle();
    }

    /// <summary>The lifecycle handlers ran, and <c>tenant.deleted</c> was written, <paramref name="times"/> times.</summary>
    private async Task AssertDeletesRecordedAsync(string tenant, int times)
    {
        host.Recorder.Deleted.Count(t => t == tenant).Should().Be(times);
        (await EntriesAsync(tenant, TenantDeleted)).Should().HaveCount(times);
    }
}
