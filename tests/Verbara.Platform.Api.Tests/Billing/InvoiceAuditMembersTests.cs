using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Xunit;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>
/// tenant-delete-settles-billing task 1.5 (design D6): the generate and issue entries keep exactly the members they had
/// before <c>InvoiceAudit</c> gained a payment status. A control: green before and after that change.
/// </summary>
public sealed class InvoiceAuditMembersTests(PlatformAdminApiFactory factory) : IClassFixture<PlatformAdminApiFactory>
{
    private readonly TenantId _tenant = new("inv-audit-" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public async Task GenerateInvoice_ShouldRecordTheSameMembers_WhenItSucceeds()
    {
        using var client = factory.CreatePlatformAdminClient();
        await factory.Services.GetRequiredService<IRateCardStore>().SaveAsync(new RateCard
        {
            RateCardId = EntityId.New(),
            TenantId = _tenant,
            Name = "Members Card",
            Currency = "USD",
            EffectiveFrom = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            IsDefault = true,
            Rates = [new RateEntry { UsageType = UsageType.VoiceInbound, UnitPrice = 0.01m, IncludedQuantity = 0m }],
        }, CancellationToken.None);

        using var response = await client.PostAsJsonAsync($"/api/management/invoices/generate?tenantId={_tenant.Value}", new
        {
            periodStart = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
            periodEnd = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var changes = await ChangesOfAsync(BillingAuditEventTypes.InvoiceGenerated);
        changes.Before.Should().BeNull();
        Members(changes.After).Should().BeEquivalentTo("periodStart", "periodEnd", "currency", "total", "status");
    }

    [Fact]
    public async Task IssueInvoice_ShouldRecordTheStatusAlone_WhenItSucceeds()
    {
        using var client = factory.CreatePlatformAdminClient();
        var invoiceId = EntityId.New();
        await factory.Services.GetRequiredService<IInvoiceStore>().SaveAsync(new Invoice
        {
            InvoiceId = invoiceId,
            TenantId = _tenant,
            PeriodStart = DateTimeOffset.UtcNow.AddDays(-30),
            PeriodEnd = DateTimeOffset.UtcNow,
            Currency = "USD",
            LineItems = [],
            Subtotal = 0m,
            Total = 0m,
            GeneratedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);

        using var response = await client.PostAsync(
            $"/api/management/invoices/{invoiceId.Value}/issue?tenantId={_tenant.Value}", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var changes = await ChangesOfAsync(BillingAuditEventTypes.InvoiceIssued);
        changes.Before!.Value.GetRawText().Should().Be("""{"status":"Draft"}""");
        changes.After!.Value.GetRawText().Should().Be("""{"status":"Issued"}""");
    }

    private static IEnumerable<string> Members(JsonElement? side) => side!.Value.EnumerateObject().Select(p => p.Name);

    private async Task<AuditChanges> ChangesOfAsync(string action)
    {
        var page = await factory.Services.GetRequiredService<IAuditStore>().SearchAsync(
            _tenant, new AuditQuery(Action: action), CancellationToken.None);
        return page.Items.Should().ContainSingle().Subject.Changes!;
    }
}
