using System.Net;
using Verbara.Platform.Api.Auth;
using Xunit;
using static Verbara.Platform.Api.Tests.Audit.TenantAuditAccessApiFactory;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.2 (design D7, owner rulings (d) and (f)): the legacy audit
/// routes <c>GET /admin/audit</c> and <c>GET /admin/audit/{entityType}/{entityId}</c> read another tenant than the
/// credential's only for a caller of the host tenant, refuse a Partner's impersonation, and refuse a principal with
/// no tenant claim (spec <c>tenant-audit-access</c> "The legacy audit routes").
/// </summary>
public sealed class LegacyAuditTenantTests : IClassFixture<TenantAuditAccessApiFactory>
{
    private readonly TenantAuditAccessApiFactory _factory;

    public LegacyAuditTenantTests(TenantAuditAccessApiFactory factory) => _factory = factory;

    [Fact]
    public async Task LegacyRoutes_ShouldReturn403WithoutRows_WhenPartnerAdminNamesItsChildInTheHeader()
    {
        using var client = _factory.ClientFor(_factory.PartnerAdmin, tenantHeader: PartnerChild);

        await AssertBothRefusedAsync(client, PartnerChild);
    }

    [Fact]
    public async Task LegacyRoutes_ShouldReturn403WithoutRows_WhenAPartnerImpersonatesItsChild()
    {
        using var client = _factory.ImpersonationClient(
            _factory.PartnerAdmin, PartnerChild, [PlatformAdminPermissions.AuditView, PlatformAdminPermissions.AuditExport]);

        await AssertBothRefusedAsync(client, PartnerChild);
    }

    [Fact]
    public async Task SearchAuditLog_ShouldReturnTheNamedTenantOnly_WhenHostAdminNamesACustomerInTheHeader()
    {
        using var client = _factory.ClientFor(_factory.HostAdmin, tenantHeader: Acme);

        await AssertSearchReadsOnlyAsync(client, Acme);
    }

    [Fact]
    public async Task SearchAuditLog_ShouldReturnTheImpersonatedTenantOnly_WhenHostImpersonates()
    {
        using var client = _factory.ImpersonationClient(_factory.HostAdmin, Acme, [PlatformAdminPermissions.AuditView]);

        await AssertSearchReadsOnlyAsync(client, Acme);
    }

    [Fact]
    public async Task SearchAuditLog_ShouldReturnOwnTenantOnly_WhenCustomerAdminReadsItsOwnTenant()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin, tenantHeader: Acme);

        await AssertSearchReadsOnlyAsync(client, Acme);
    }

    [Fact]
    public async Task SearchAuditLog_ShouldReturnOwnTenantOnly_WhenPartnerAdminReadsItsOwnTenant()
    {
        using var client = _factory.ClientFor(_factory.PartnerAdmin, tenantHeader: Partner);

        await AssertSearchReadsOnlyAsync(client, Partner);
    }

    [Fact]
    public async Task LegacyRoutes_ShouldReturn403_WhenThePrincipalCarriesNoTenantClaim()
    {
        using var client = _factory.NoTenantClaimClient(Acme);

        await AssertBothRefusedAsync(client, Acme);
    }

    private async Task AssertBothRefusedAsync(HttpClient client, string tenantId)
    {
        using (var search = await client.GetAsync("/api/v1/admin/audit?pageSize=200"))
        {
            var body = await search.Content.ReadAsStringAsync();
            search.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: body);
            foreach (var id in _factory.SeededEntryIds(tenantId))
                body.Should().NotContain(id);
        }

        using var history = await client.GetAsync($"/api/v1/admin/audit/User/tra-subject-{tenantId}");
        var historyBody = await history.Content.ReadAsStringAsync();
        history.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: historyBody);
        foreach (var id in _factory.SeededEntryIds(tenantId))
            historyBody.Should().NotContain(id);
    }

    private async Task AssertSearchReadsOnlyAsync(HttpClient client, string tenantId)
    {
        using var response = await client.GetAsync("/api/v1/admin/audit?pageSize=200");

        var items = await AuditBodies.ItemsAsync(response);
        items.Select(i => AuditBodies.StringOf(i, "tenantId")).Should().OnlyContain(t => t == tenantId);
        var ids = items.Select(i => AuditBodies.StringOf(i, "entryId")).ToList();
        ids.Should().Contain(_factory.SeededEntryIds(tenantId));
        if (tenantId == Partner)
            ids.Should().NotContain(_factory.SeededEntryIds(PartnerChild), because: "none of the Partner's children");
        ids.Should().NotContain(_factory.SeededEntryIds(Globex));
    }
}
