using System.Net;
using Verbara.Platform.Storage.Postgres.Seeds;
using Xunit;
using static Verbara.Platform.Api.Tests.Audit.TenantAuditAccessApiFactory;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.2 (design D9, owner ruling (ii)): <c>GET /admin/auth/events</c>
/// keeps reading the credential's tenant, and refuses a Partner's impersonation of its child, a Partner naming its
/// child in the tenant header, and a principal with no tenant claim (spec <c>tenant-audit-access</c> "The sign-in
/// events").
/// </summary>
public sealed class AuthEventsTenantScopeTests : IClassFixture<TenantAuditAccessApiFactory>
{
    private const string Route = "/api/v1/admin/auth/events?pageSize=200";

    private readonly TenantAuditAccessApiFactory _factory;

    public AuthEventsTenantScopeTests(TenantAuditAccessApiFactory factory) => _factory = factory;

    [Fact]
    public async Task ListEvents_ShouldReturn403WithoutEvents_WhenPartnerAdminNamesItsChildInTheHeader()
    {
        using var client = _factory.ClientFor(_factory.PartnerAdmin, tenantHeader: PartnerChild);

        await AssertRefusedAsync(client, PartnerChild, Partner);
    }

    [Fact]
    public async Task ListEvents_ShouldReturn403WithoutEvents_WhenAPartnerImpersonatesItsChild()
    {
        using var client = _factory.ImpersonationClient(
            _factory.PartnerAdmin, PartnerChild, RoleTemplateSeeder.GetTemplatePermissions("admin"));

        await AssertRefusedAsync(client, PartnerChild, Partner);
    }

    [Fact]
    public async Task ListEvents_ShouldReturnOwnEventsOnly_WhenCustomerAdminReads()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin, tenantHeader: Acme);

        await AssertReadsOnlyAsync(client, Acme);
    }

    [Fact]
    public async Task ListEvents_ShouldReturnHostEventsOnly_WhenHostAdminNamesACustomerInTheHeader()
    {
        // The header is not followed here (design D3, Non-goals): the host reads its own sign-in events.
        using var client = _factory.ClientFor(_factory.HostAdmin, tenantHeader: Acme);

        await AssertReadsOnlyAsync(client, Host);
    }

    [Fact]
    public async Task ListEvents_ShouldReturnTheImpersonatedTenantOnly_WhenHostImpersonates()
    {
        using var client = _factory.ImpersonationClient(
            _factory.HostAdmin, Acme, RoleTemplateSeeder.GetTemplatePermissions("admin"));

        await AssertReadsOnlyAsync(client, Acme);
    }

    [Fact]
    public async Task ListEvents_ShouldReturn403_WhenThePrincipalCarriesNoTenantClaim()
    {
        using var client = _factory.NoTenantClaimClient(Acme);

        using var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: await response.Content.ReadAsStringAsync());
    }

    private async Task AssertRefusedAsync(HttpClient client, params string[] absentTenants)
    {
        using var response = await client.GetAsync(Route);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: body);
        foreach (var tenantId in absentTenants)
        {
            foreach (var id in _factory.SeededSignInEventIds(tenantId))
                body.Should().NotContain(id);
        }
    }

    private async Task AssertReadsOnlyAsync(HttpClient client, string tenantId)
    {
        using var response = await client.GetAsync(Route);

        var items = await AuditBodies.ItemsAsync(response);
        items.Select(i => AuditBodies.StringOf(i, "tenantId")).Should().OnlyContain(t => t == tenantId);
        items.Select(i => AuditBodies.StringOf(i, "eventId")).Should().Contain(_factory.SeededSignInEventIds(tenantId));
    }
}
