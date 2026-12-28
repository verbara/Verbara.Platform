using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>
/// tenant-delete-settles-billing task 2.2 (design D5): the three routes that open an invoice answer 409
/// <c>tenant-deleted</c> for a <c>Deleted</c> tenant and write nothing; the refusals before that check keep their place.
/// </summary>
public sealed class DeletedTenantInvoiceRouteTests(PlatformAdminApiFactory platform, PartnerApiFactory partner)
    : IClassFixture<PlatformAdminApiFactory>, IClassFixture<PartnerApiFactory>
{
    private const string TenantDeletedBody = """{"error":"tenant-deleted"}""";
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    // ─── POST /management/invoices/generate ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerateInvoice_ShouldAnswer409AndWriteNothing_WhenTheTenantIsDeleted(bool hasRateCard)
    {
        using var client = platform.CreatePlatformAdminClient();
        var acme = await SeedTenantAsync(platform.Services, TenantStatus.Deleted);
        if (hasRateCard)
            await SeedCardAsync(platform.Services, acme);

        using var response = await GenerateAsync(client, acme);

        await AssertTenantDeletedAsync(response);
        (await InvoicesAsync(platform.Services, acme)).Should().BeEmpty();
        (await EntriesAsync(acme, BillingAuditEventTypes.InvoiceGenerated)).Should().BeEmpty();
    }

    // ─── POST /management/invoices/{id}/issue ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task IssueInvoice_ShouldAnswer409AndLeaveItVoid_WhenTheDeleteVoidedIt()
    {
        using var client = platform.CreatePlatformAdminClient();
        var acme = await SeedTenantAsync(platform.Services, TenantStatus.Active);
        var draft = await SeedDraftAsync(acme);
        using var deleted = await client.DeleteAsync($"/api/v1/management/tenants/{acme}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var response = await IssueAsync(client, acme, draft.InvoiceId);

        await AssertTenantDeletedAsync(response);
        (await InvoicesAsync(platform.Services, acme)).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(draft, o => o.Excluding(i => i.Status))
            .And.Match<Invoice>(i => i.Status == InvoiceStatus.Void && i.DueDate == null);
        (await EntriesAsync(acme, BillingAuditEventTypes.InvoiceIssued)).Should().BeEmpty();
    }

    [Fact]
    public async Task IssueInvoice_ShouldAnswer409AndLeaveItDraft_WhenTheTenantWasDeletedWithItOpen()
    {
        using var client = platform.CreatePlatformAdminClient();
        var acme = await SeedTenantAsync(platform.Services, TenantStatus.Deleted);
        var draft = await SeedDraftAsync(acme);

        using var response = await IssueAsync(client, acme, draft.InvoiceId);

        await AssertTenantDeletedAsync(response);
        (await InvoicesAsync(platform.Services, acme)).Should().ContainSingle().Which.Should().BeEquivalentTo(draft);
        (await EntriesAsync(acme, BillingAuditEventTypes.InvoiceIssued)).Should().BeEmpty();
    }

    // Control: green before and after this change.
    [Fact]
    public async Task IssueInvoice_ShouldAnswer404_WhenADeletedTenantHasNoSuchInvoice()
    {
        using var client = platform.CreatePlatformAdminClient();
        var acme = await SeedTenantAsync(platform.Services, TenantStatus.Deleted);

        using var response = await IssueAsync(client, acme, EntityId.New());

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // Control: green before and after this change.
    [Fact]
    public async Task GenerateThenIssueInvoice_ShouldSucceed_WhenTheTenantIsLive()
    {
        using var client = platform.CreatePlatformAdminClient();
        var acme = await SeedTenantAsync(platform.Services, TenantStatus.Active);
        await SeedCardAsync(platform.Services, acme);

        using var generated = await GenerateAsync(client, acme);
        generated.StatusCode.Should().Be(HttpStatusCode.Created, await generated.Content.ReadAsStringAsync());
        var draft = (await InvoicesAsync(platform.Services, acme)).Should().ContainSingle().Subject;
        using var issued = await IssueAsync(client, acme, draft.InvoiceId);

        issued.StatusCode.Should().Be(HttpStatusCode.OK, await issued.Content.ReadAsStringAsync());
        (await InvoicesAsync(platform.Services, acme)).Should().ContainSingle()
            .Which.Should().Match<Invoice>(i => i.Status == InvoiceStatus.Issued && i.DueDate != null);
    }

    // ─── POST /partner/customers/{customerId}/invoices/generate ──────────────────────────────────────────────────

    [Fact]
    public async Task GenerateCustomerInvoice_ShouldAnswer409AndWriteNothing_WhenThePartnersCustomerIsDeleted()
    {
        using var client = partner.CreatePartnerClient();
        await SeedPartnerCardsAsync();
        var acme = await SeedTenantAsync(partner.Services, TenantStatus.Deleted, PartnerApiFactory.PartnerTenantId);

        using var response = await GenerateForCustomerAsync(client, acme);

        await AssertTenantDeletedAsync(response);
        await AssertNothingWrittenForCustomerAsync(partner, acme);
    }

    [Fact]
    public async Task GenerateCustomerInvoice_ShouldAnswer409_WhenTheCustomerIsDeletedAndNoRateCardExists()
    {
        await using var bare = new PartnerApiFactory();
        using var client = bare.CreatePartnerClient();
        var acme = await SeedTenantAsync(bare.Services, TenantStatus.Deleted, PartnerApiFactory.PartnerTenantId);

        using var response = await GenerateForCustomerAsync(client, acme);

        await AssertTenantDeletedAsync(response);
        await AssertNothingWrittenForCustomerAsync(bare, acme);
    }

    // Control: green before and after this change.
    [Fact]
    public async Task GenerateCustomerInvoice_ShouldAnswer404_WhenTheDeletedCustomerIsAnotherPartners()
    {
        using var client = partner.CreatePartnerClient();
        await SeedPartnerCardsAsync();
        var other = await SeedTenantAsync(partner.Services, TenantStatus.Active, PartnerApiFactory.HostTenantId, TenantType.Partner);
        var acme = await SeedTenantAsync(partner.Services, TenantStatus.Deleted, other);

        using var response = await GenerateForCustomerAsync(client, acme);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("tenant-deleted");
        await AssertNothingWrittenForCustomerAsync(partner, acme);
    }

    // Control: green before and after this change.
    [Fact]
    public async Task GenerateCustomerInvoice_ShouldSucceed_WhenThePartnersCustomerIsLive()
    {
        using var client = partner.CreatePartnerClient();
        await SeedPartnerCardsAsync();
        var acme = await SeedTenantAsync(partner.Services, TenantStatus.Active, PartnerApiFactory.PartnerTenantId);

        using var response = await GenerateForCustomerAsync(client, acme);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        (await InvoicesAsync(partner.Services, acme)).Should().ContainSingle();
        (await RevenueAsync(partner, acme)).Should().ContainSingle();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────────────────────────────────────────

    private static async Task<string> SeedTenantAsync(
        IServiceProvider services,
        TenantStatus status,
        string parent = PlatformAdminApiFactory.HostTenantId,
        TenantType type = TenantType.Customer)
    {
        var id = $"acme-{Guid.NewGuid().ToString("N")[..8]}";
        await services.GetRequiredService<ITenantStore>().UpsertAsync(new Tenant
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

    private static Task SeedCardAsync(IServiceProvider services, string tenant) =>
        services.GetRequiredService<IRateCardStore>().SaveAsync(new RateCard
        {
            RateCardId = EntityId.New(),
            TenantId = new TenantId(tenant),
            Name = $"{tenant} card",
            Currency = "USD",
            EffectiveFrom = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            IsDefault = true,
            Rates = [new RateEntry { UsageType = UsageType.VoiceInbound, UnitPrice = 0.01m }],
        }, CancellationToken.None);

    private async Task SeedPartnerCardsAsync()
    {
        await SeedCardAsync(partner.Services, PartnerApiFactory.HostTenantId);
        await SeedCardAsync(partner.Services, PartnerApiFactory.PartnerTenantId);
    }

    private async Task<Invoice> SeedDraftAsync(string tenant)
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
            GeneratedAt = T0,
        };
        await platform.Services.GetRequiredService<IInvoiceStore>().SaveAsync(invoice, CancellationToken.None);
        return invoice;
    }

    private static Task<HttpResponseMessage> GenerateAsync(HttpClient client, string tenant) =>
        client.PostAsJsonAsync($"/api/v1/management/invoices/generate?tenantId={tenant}", new
        {
            periodStart = T0.AddMonths(-1),
            periodEnd = T0,
        });

    private static Task<HttpResponseMessage> IssueAsync(HttpClient client, string tenant, EntityId invoiceId) =>
        client.PostAsync($"/api/v1/management/invoices/{invoiceId.Value}/issue?tenantId={tenant}", content: null);

    private static Task<HttpResponseMessage> GenerateForCustomerAsync(HttpClient client, string customer) =>
        client.PostAsync($"/api/v1/partner/customers/{customer}/invoices/generate", content: null);

    private static async Task AssertTenantDeletedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Be(TenantDeletedBody);
    }

    private static Task<IReadOnlyList<Invoice>> InvoicesAsync(IServiceProvider services, string tenant) =>
        services.GetRequiredService<IInvoiceStore>().ListAsync(new TenantId(tenant), 1, 50, CancellationToken.None);

    private async Task<IReadOnlyList<AuditEntry>> EntriesAsync(string tenant, string action) =>
        (await platform.Services.GetRequiredService<IAuditStore>().SearchAsync(
            new TenantId(tenant), new AuditQuery(Action: action), CancellationToken.None)).Items;

    private static async Task<IEnumerable<PartnerRevenueRecord>> RevenueAsync(PartnerApiFactory factory, string customer) =>
        (await factory.RevenueStore.ListAsync(new TenantId(PartnerApiFactory.PartnerTenantId), null, null, CancellationToken.None))
            .Where(r => r.CustomerTenantId.Value == customer);

    private static async Task AssertNothingWrittenForCustomerAsync(PartnerApiFactory factory, string customer)
    {
        (await InvoicesAsync(factory.Services, customer)).Should().BeEmpty();
        (await RevenueAsync(factory, customer)).Should().BeEmpty();
    }
}
