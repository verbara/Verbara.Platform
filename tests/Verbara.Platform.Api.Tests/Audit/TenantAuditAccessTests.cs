using System.Net;
using Xunit;
using static Verbara.Platform.Api.Tests.Audit.TenantAuditAccessApiFactory;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.1: every tenant's caller holding the permission reads and
/// exports its own tenant's audit on <c>GET /admin/audit/events</c> and <c>GET /admin/audit/export</c>
/// (spec <c>tenant-audit-access</c>). Written against the code that refuses them (403 for any non-host tenant).
/// </summary>
public sealed class TenantAuditAccessTests : IClassFixture<TenantAuditAccessApiFactory>
{
    private const string Events = "/api/v1/admin/audit/events?pageSize=500";

    private readonly TenantAuditAccessApiFactory _factory;

    public TenantAuditAccessTests(TenantAuditAccessApiFactory factory) => _factory = factory;

    [Fact]
    public async Task GetEvents_ShouldReturnOnlyOwnEventsAndOwnRetention_WhenCustomerAdminReadsWithoutTenantId()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin);

        using var response = await client.GetAsync(Events);

        var items = await AuditBodies.ItemsAsync(response);
        items.Select(i => AuditBodies.StringOf(i, "tenantId")).Should().OnlyContain(t => t == Acme);
        var ids = items.Select(i => AuditBodies.StringOf(i, "entryId")).ToList();
        ids.Should().Contain(_factory.SeededEntryIds(Acme));
        ids.Should().NotContain(_factory.SeededEntryIds(Globex));
        response.Headers.GetValues(Verbara.Platform.Api.Endpoints.Audit.AuditAdminEndpoints.RetentionHeader).Should().Equal(
            ["30"], because: "acme is on the Pro plan (30 days), the host on another: the header follows the scoped tenant");
    }

    [Fact]
    public async Task Export_ShouldStreamOnlyOwnRows_WhenCustomerAdminExportsCsv()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin);

        using var response = await client.GetAsync("/api/v1/admin/audit/export?format=csv");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: text);
        response.Content.Headers.ContentDisposition?.DispositionType.Should().Be("attachment");
        var ids = AuditBodies.CsvEntryIds(text);
        ids.Should().Contain(_factory.SeededEntryIds(Acme));
        ids.Should().NotContain(_factory.SeededEntryIds(Globex));
        ids.Should().NotContain(_factory.SeededEntryIds(Host));
    }

    [Fact]
    public async Task Export_ShouldStreamOnlyOwnRows_WhenCustomerAdminExportsJson()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin);

        using var response = await client.GetAsync("/api/v1/admin/audit/export?format=json");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: text);
        var rows = AuditBodies.ArrayOf(text);
        rows.Select(r => AuditBodies.StringOf(r, "tenantId")).Should().OnlyContain(t => t == Acme);
        rows.Select(r => AuditBodies.StringOf(r, "entryId")).Should().Contain(_factory.SeededEntryIds(Acme));
    }

    [Fact]
    public async Task GetEvents_ShouldReturnOnlyOwnEvents_WhenPartnerAdminReads()
    {
        using var client = _factory.ClientFor(_factory.PartnerAdmin);

        using var response = await client.GetAsync(Events);

        var items = await AuditBodies.ItemsAsync(response);
        items.Select(i => AuditBodies.StringOf(i, "tenantId")).Should().OnlyContain(t => t == Partner,
            because: "a Partner reads its own trail, none of its child Customer's");
        items.Select(i => AuditBodies.StringOf(i, "entryId")).Should().Contain(_factory.SeededEntryIds(Partner));
    }

    [Fact]
    public async Task GetEvents_ShouldReturnOwnEvents_WhenSupervisorIsGrantedTheViewPermission()
    {
        using var client = _factory.ClientFor(_factory.AcmeSupervisor);

        using var response = await client.GetAsync(Events);

        var items = await AuditBodies.ItemsAsync(response);
        items.Select(i => AuditBodies.StringOf(i, "tenantId")).Should().OnlyContain(t => t == Acme);
        items.Select(i => AuditBodies.StringOf(i, "entryId")).Should().Contain(_factory.SeededEntryIds(Acme));
    }
}
