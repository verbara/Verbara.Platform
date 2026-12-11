using System.Net;
using Verbara.Platform.Api.Auth;
using Xunit;
using static Verbara.Platform.Api.Tests.Audit.TenantAuditAccessApiFactory;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.2: which tenant <c>GET /admin/audit/events</c> and
/// <c>GET /admin/audit/export</c> read, and who is refused (spec <c>tenant-audit-access</c>). A foreign
/// <c>tenantId</c> is honoured only for an <c>Admin</c>-role caller of the host tenant; the scope comes from the
/// credential, never from the tenant header; management keys pass on a scope; an impersonation token passes on a
/// minted permission, and never when a Partner minted it.
/// </summary>
public sealed class TenantAuditScopeTests : IClassFixture<TenantAuditAccessApiFactory>
{
    private const string View = PlatformAdminPermissions.AuditView;
    private const string Export = PlatformAdminPermissions.AuditExport;

    private readonly TenantAuditAccessApiFactory _factory;

    public TenantAuditScopeTests(TenantAuditAccessApiFactory factory) => _factory = factory;

    // ─── A foreign tenantId ──────────────────────────────────────────────────

    [Fact]
    public async Task EventsAndExport_ShouldReturn403WithoutRows_WhenCustomerAdminAsksForAnotherTenant()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin);

        await AssertRefusedAsync(client, $"?tenantId={Globex}", Globex);
    }

    [Fact]
    public async Task EventsAndExport_ShouldReturn403WithoutRows_WhenPartnerAdminAsksForItsChild()
    {
        using var client = _factory.ClientFor(_factory.PartnerAdmin);

        await AssertRefusedAsync(client, $"?tenantId={PartnerChild}", PartnerChild);
    }

    [Fact]
    public async Task EventsAndExport_ShouldReturn403WithoutRows_WhenTenantIdIsACaseVariantOfTheCallersOwn()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin);

        await AssertRefusedAsync(client, "?tenantId=ACME", Acme);
    }

    [Fact]
    public async Task GetEvents_ShouldReturnOwnEvents_WhenTenantIdIsTheCallersOwn()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin);

        using var response = await client.GetAsync($"/api/v1/admin/audit/events?pageSize=500&tenantId={Acme}");

        await AssertOnlyTenantAsync(response, Acme);
    }

    [Fact]
    public async Task EventsAndExport_ShouldReturn403WithoutRows_WhenHostCustomRoleAsksForAnotherTenant()
    {
        // Owner ruling (e): crossing tenants needs the Admin role as well as the permission.
        using var client = _factory.ClientFor(_factory.HostAuditor);

        await AssertRefusedAsync(client, $"?tenantId={Acme}", Acme);
    }

    [Fact]
    public async Task GetEvents_ShouldReturnHostEventsOnly_WhenHostCustomRoleReadsWithoutTenantId()
    {
        using var client = _factory.ClientFor(_factory.HostAuditor);

        using var response = await client.GetAsync("/api/v1/admin/audit/events?pageSize=500");

        await AssertOnlyTenantAsync(response, Host);
    }

    [Fact]
    public async Task EventsAndExport_ShouldReturnTheNamedTenantOnly_WhenHostAdminAsksForACustomer()
    {
        using var client = _factory.ClientFor(_factory.HostAdmin);

        using (var events = await client.GetAsync($"/api/v1/admin/audit/events?pageSize=500&tenantId={Acme}"))
            await AssertOnlyTenantAsync(events, Acme);

        using var export = await client.GetAsync($"/api/v1/admin/audit/export?format=json&tenantId={Acme}");
        var text = await export.Content.ReadAsStringAsync();
        export.StatusCode.Should().Be(HttpStatusCode.OK, because: text);
        var rows = AuditBodies.ArrayOf(text);
        rows.Select(r => AuditBodies.StringOf(r, "tenantId")).Should().OnlyContain(t => t == Acme);
        rows.Select(r => AuditBodies.StringOf(r, "entryId")).Should().Contain(_factory.SeededEntryIds(Acme));
    }

    // ─── The tenant header is not the scope ──────────────────────────────────

    [Fact]
    public async Task EventsAndExport_ShouldReturn403WithoutRows_WhenPartnerAdminNamesItsChildInTheHeader()
    {
        // Owner ruling (g): the request named the child; answering with the Partner's own trail would answer another
        // tenant than the one asked for.
        using var client = _factory.ClientFor(_factory.PartnerAdmin, tenantHeader: PartnerChild);

        await AssertRefusedAsync(client, string.Empty, PartnerChild, alsoAbsent: Partner);
    }

    [Fact]
    public async Task EventsAndExport_ShouldReturn403_WhenThePrincipalCarriesNoTenantClaim()
    {
        using var client = _factory.NoTenantClaimClient(Acme);

        await AssertRefusedAsync(client, string.Empty, Acme);
    }

    // ─── Who passes the gate ─────────────────────────────────────────────────

    [Fact]
    public async Task GetEvents_ShouldReturn403_WhenAgentLacksTheViewPermission()
    {
        using var client = _factory.ClientFor(_factory.AcmeAgent);

        using var response = await client.GetAsync("/api/v1/admin/audit/events");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Export_ShouldReturn403WithoutRows_WhenSupervisorHoldsViewWithoutExport()
    {
        using var client = _factory.ClientFor(_factory.AcmeSupervisor);

        using var response = await client.GetAsync("/api/v1/admin/audit/export?format=csv");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertNoSeededRowAsync(response, Acme);
    }

    [Fact]
    public async Task EventsAndExport_ShouldAdmitOnTheRole_WhenAdminUserLacksTheAuditPermissions()
    {
        // The spec's stated exception: an Admin-role user passes every permission gate on its role.
        using var client = _factory.ClientFor(_factory.AcmeAdminWithoutAuditPermissions);

        using (var events = await client.GetAsync("/api/v1/admin/audit/events?pageSize=500"))
            await AssertOnlyTenantAsync(events, Acme);

        using var export = await client.GetAsync("/api/v1/admin/audit/export?format=csv");
        var text = await export.Content.ReadAsStringAsync();
        export.StatusCode.Should().Be(HttpStatusCode.OK, because: text);
        AuditBodies.CsvEntryIds(text).Should().Contain(_factory.SeededEntryIds(Acme))
            .And.NotContain(_factory.SeededEntryIds(Host));
    }

    [Fact]
    public async Task GetEvents_ShouldReturn403_WhenManagementKeyHasNoAuditScope()
    {
        using var client = _factory.ManagementKeyClient(BillingManagementKey);

        using var response = await client.GetAsync("/api/v1/admin/audit/events");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Export_ShouldStreamTheNamedTenantOnly_WhenBlanketManagementKeyAsksForACustomer()
    {
        using var client = _factory.ManagementKeyClient(BlanketManagementKey);

        using var response = await client.GetAsync($"/api/v1/admin/audit/export?format=csv&tenantId={Acme}");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: text);
        var ids = AuditBodies.CsvEntryIds(text);
        ids.Should().Contain(_factory.SeededEntryIds(Acme));
        ids.Should().NotContain(_factory.SeededEntryIds(Host)).And.NotContain(_factory.SeededEntryIds(Globex));
    }

    // ─── Impersonation ───────────────────────────────────────────────────────

    [Fact]
    public async Task GetEvents_ShouldReadTheImpersonatedTenantOnly_WhenHostImpersonationCarriesTheViewPermission()
    {
        using var client = _factory.ImpersonationClient(_factory.HostAdmin, Acme, [View], readOnly: true);

        using (var own = await client.GetAsync("/api/v1/admin/audit/events?pageSize=500"))
            await AssertOnlyTenantAsync(own, Acme);

        using var foreign = await client.GetAsync($"/api/v1/admin/audit/events?pageSize=500&tenantId={Globex}");
        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertNoSeededRowAsync(foreign, Globex);
    }

    [Fact]
    public async Task Export_ShouldReturn403_WhenHostImpersonationDoesNotCarryTheExportPermission()
    {
        using var client = _factory.ImpersonationClient(_factory.HostAdmin, Acme, [View], readOnly: true);

        using var response = await client.GetAsync("/api/v1/admin/audit/export?format=csv");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertNoSeededRowAsync(response, Acme);
    }

    [Fact]
    public async Task EventsAndExport_ShouldReturn403WithoutRows_WhenAPartnerImpersonatesItsChild()
    {
        // Owner ruling (a): a Partner does not read its child's audit, not even by impersonating it.
        using var client = _factory.ImpersonationClient(_factory.PartnerAdmin, PartnerChild, [View, Export]);

        await AssertRefusedAsync(client, string.Empty, PartnerChild);
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>Both routes, with <paramref name="query"/>: 403, and no seeded row of the named tenants in either body.</summary>
    private async Task AssertRefusedAsync(HttpClient client, string query, string absent, string? alsoAbsent = null)
    {
        var separator = query.Length == 0 ? "?" : "&";
        using (var events = await client.GetAsync($"/api/v1/admin/audit/events{query}{separator}pageSize=500"))
        {
            events.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: await events.Content.ReadAsStringAsync());
            await AssertNoSeededRowAsync(events, absent, alsoAbsent);
        }

        foreach (var format in new[] { "csv", "json" })
        {
            using var export = await client.GetAsync($"/api/v1/admin/audit/export{query}{separator}format={format}");
            export.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: $"{format}: {await export.Content.ReadAsStringAsync()}");
            await AssertNoSeededRowAsync(export, absent, alsoAbsent);
        }
    }

    private async Task AssertNoSeededRowAsync(HttpResponseMessage response, string tenantId, string? alsoTenantId = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        foreach (var id in _factory.SeededEntryIds(tenantId))
            body.Should().NotContain(id);
        if (alsoTenantId is not null)
        {
            foreach (var id in _factory.SeededEntryIds(alsoTenantId))
                body.Should().NotContain(id);
        }
    }

    private async Task AssertOnlyTenantAsync(HttpResponseMessage response, string tenantId)
    {
        var items = await AuditBodies.ItemsAsync(response);
        items.Select(i => AuditBodies.StringOf(i, "tenantId")).Should().OnlyContain(t => t == tenantId);
        items.Select(i => AuditBodies.StringOf(i, "entryId")).Should().Contain(_factory.SeededEntryIds(tenantId));
    }
}
