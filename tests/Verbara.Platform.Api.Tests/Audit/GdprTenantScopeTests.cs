using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Core.Notifications;
using Verbara.Platform.Identity;
using Xunit;
using static Verbara.Platform.Api.Tests.Audit.TenantAuditAccessApiFactory;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.2 (design D8 and D9, owner rulings (h) and (i)): the GDPR
/// contact export and the three GDPR purge routes act on another tenant than the credential's only for a caller of
/// the host tenant; a Partner reaching its child through the tenant header or its own impersonation is refused before
/// anything is read, deleted, counted, notified, published or audited (spec <c>tenant-audit-access</c>).
/// </summary>
public sealed class GdprTenantScopeTests : IClassFixture<TenantAuditAccessApiFactory>
{
    private const string AccessRevokedEventType = "user.access_revoked";

    private readonly TenantAuditAccessApiFactory _factory;

    public GdprTenantScopeTests(TenantAuditAccessApiFactory factory) => _factory = factory;

    // ─── POST /admin/gdpr/export ─────────────────────────────────────────────

    [Fact]
    public async Task Export_ShouldReturn403WithoutTheContact_WhenPartnerAdminNamesItsChildInTheHeader()
    {
        var (contactId, entryId) = await _factory.NewContactWithAuditAsync(PartnerChild);
        using var client = _factory.ClientFor(_factory.PartnerAdmin, tenantHeader: PartnerChild);

        await AssertExportRefusedAsync(client, contactId, entryId);
    }

    [Fact]
    public async Task Export_ShouldReturn403WithoutTheContact_WhenAPartnerImpersonatesItsChild()
    {
        var (contactId, entryId) = await _factory.NewContactWithAuditAsync(PartnerChild);
        using var client = PartnerImpersonationClient();

        await AssertExportRefusedAsync(client, contactId, entryId);
    }

    [Fact]
    public async Task Export_ShouldExportTheContactWithItsAuditTrail_WhenCustomerAdminExportsItsOwn()
    {
        var (contactId, entryId) = await _factory.NewContactWithAuditAsync(Acme);
        using var client = _factory.ClientFor(_factory.AcmeAdmin, tenantHeader: Acme);

        using var response = await client.PostAsync("/api/v1/admin/gdpr/export", JsonBody($$"""{"contactId":"{{contactId}}"}"""));

        using var doc = await OkJsonAsync(response);
        AuditBodies.StringOf(AuditBodies.Member(doc.RootElement, "subject"), "tenantId").Should().Be(Acme);
        AuditBodies.Member(doc.RootElement, "auditEntries").EnumerateArray()
            .Select(e => AuditBodies.StringOf(e, "entryId")).Should().Contain(entryId);
    }

    [Fact]
    public async Task Export_ShouldExportTheCustomerContact_WhenHostAdminNamesTheCustomerInTheHeader()
    {
        var (contactId, _) = await _factory.NewContactWithAuditAsync(Acme);
        using var client = _factory.ClientFor(_factory.HostAdmin, tenantHeader: Acme);

        using var response = await client.PostAsync("/api/v1/admin/gdpr/export", JsonBody($$"""{"contactId":"{{contactId}}"}"""));

        using var doc = await OkJsonAsync(response);
        AuditBodies.StringOf(AuditBodies.Member(doc.RootElement, "subject"), "tenantId").Should().Be(Acme);
    }

    [Fact]
    public async Task Export_ShouldReturn403_WhenThePrincipalCarriesNoTenantClaim()
    {
        var (contactId, entryId) = await _factory.NewContactWithAuditAsync(Acme);
        using var client = _factory.NoTenantClaimClient(Acme);

        await AssertExportRefusedAsync(client, contactId, entryId);
    }

    // ─── The purge routes ────────────────────────────────────────────────────

    [Fact]
    public async Task PurgeRoutes_ShouldReturn403AndChangeNothing_WhenPartnerAdminNamesItsChildInTheHeader()
    {
        using var client = _factory.ClientFor(_factory.PartnerAdmin, tenantHeader: PartnerChild);

        await AssertPurgeRoutesRefusedAsync(client);
    }

    [Fact]
    public async Task PurgeRoutes_ShouldReturn403AndChangeNothing_WhenAPartnerImpersonatesItsChild()
    {
        using var client = PartnerImpersonationClient();

        await AssertPurgeRoutesRefusedAsync(client);
    }

    [Fact]
    public async Task PurgeRoutes_ShouldPurgeInTheCallersTenant_WhenCustomerAdminPurgesItsOwnData()
    {
        using var client = _factory.ClientFor(_factory.AcmeAdmin, tenantHeader: Acme);

        await AssertPurgeRoutesPurgeInAcmeAsync(client);
    }

    [Fact]
    public async Task PurgeRoutes_ShouldPurgeInTheCustomer_WhenHostAdminNamesTheCustomerInTheHeader()
    {
        using var client = _factory.ClientFor(_factory.HostAdmin, tenantHeader: Acme);

        await AssertPurgeRoutesPurgeInAcmeAsync(client);
    }

    [Fact]
    public async Task PurgeRoutes_ShouldReturn403_WhenThePrincipalCarriesNoTenantClaim()
    {
        var (contactId, _) = await _factory.NewContactWithAuditAsync(Acme);
        var user = await _factory.NewUserWithSessionAsync(Acme);
        using var client = _factory.NoTenantClaimClient(Acme);

        using (var preview = await client.GetAsync($"/api/v1/admin/gdpr/purge-preview?userId={user.UserId.Value}"))
            preview.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: await preview.Content.ReadAsStringAsync());
        using (var purge = await PurgeContactAsync(client, contactId))
            purge.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: await purge.Content.ReadAsStringAsync());
        using (var purgeUser = await PurgeUserAsync(client, user))
            purgeUser.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: await purgeUser.Content.ReadAsStringAsync());

        (await _factory.ContactExistsAsync(Acme, contactId)).Should().BeTrue();
        _factory.GetUser(user.UserId.Value, Acme).Should().NotBeNull();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private HttpClient PartnerImpersonationClient() =>
        _factory.ImpersonationClient(
            _factory.PartnerAdmin, PartnerChild, Storage.Postgres.Seeds.RoleTemplateSeeder.GetTemplatePermissions("admin"));

    private static async Task AssertExportRefusedAsync(HttpClient client, string contactId, string entryId)
    {
        using var response = await client.PostAsync("/api/v1/admin/gdpr/export", JsonBody($$"""{"contactId":"{{contactId}}"}"""));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: body);
        body.Should().NotContain(contactId).And.NotContain(entryId);
    }

    /// <summary>
    /// The three purge routes against a fresh contact and user of <see cref="PartnerChild"/>: each 403, the preview
    /// with no count, and afterwards the contact and the user exist, the user's refresh token is active, no
    /// <c>user.access_revoked</c> event was published for it, and the child has no new purge notification and no new
    /// <c>user.deleted</c> entry.
    /// </summary>
    private async Task AssertPurgeRoutesRefusedAsync(HttpClient client)
    {
        var (contactId, _) = await _factory.NewContactWithAuditAsync(PartnerChild);
        var user = await _factory.NewUserWithSessionAsync(PartnerChild);
        var notificationsBefore = await PurgeNotificationCountAsync();
        var deletedBefore = (await _factory.AuditEntriesAsync(PartnerChild, "user.deleted")).Count;
        using var published = new EventCapture(_factory.Services.GetRequiredService<PlatformEventBus>());

        using (var preview = await client.GetAsync($"/api/v1/admin/gdpr/purge-preview?userId={user.UserId.Value}"))
        {
            var body = await preview.Content.ReadAsStringAsync();
            preview.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: body);
            body.Should().NotContainEquivalentOf("authEventCount");
        }

        using (var purge = await PurgeContactAsync(client, contactId))
            purge.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: await purge.Content.ReadAsStringAsync());
        using (var purgeUser = await PurgeUserAsync(client, user))
            purgeUser.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: await purgeUser.Content.ReadAsStringAsync());

        (await _factory.ContactExistsAsync(PartnerChild, contactId)).Should().BeTrue(because: "a refused purge deletes nothing");
        _factory.GetUser(user.UserId.Value, PartnerChild).Should().NotBeNull(because: "a refused purge deletes nothing");
        (await _factory.ActiveRefreshTokensAsync(user)).Should().NotBeEmpty(because: "a refused purge ends no session");
        published.Snapshot().Should().NotContain(e => e.Type == AccessRevokedEventType
            && e.Metadata.UserId == user.UserId.Value);
        (await PurgeNotificationCountAsync()).Should().Be(notificationsBefore);
        (await _factory.AuditEntriesAsync(PartnerChild, "user.deleted")).Should().HaveCount(deletedBefore);
    }

    private async Task AssertPurgeRoutesPurgeInAcmeAsync(HttpClient client)
    {
        var (contactId, _) = await _factory.NewContactWithAuditAsync(Acme);
        var user = await _factory.NewUserWithSessionAsync(Acme);

        using (var preview = await client.GetAsync($"/api/v1/admin/gdpr/purge-preview?userId={user.UserId.Value}"))
        {
            using var doc = await OkJsonAsync(preview);
            AuditBodies.StringOf(doc.RootElement, "tenantId").Should().Be(Acme);
        }

        using (var purge = await PurgeContactAsync(client, contactId))
            purge.StatusCode.Should().Be(HttpStatusCode.OK, because: await purge.Content.ReadAsStringAsync());
        using (var purgeUser = await PurgeUserAsync(client, user))
            purgeUser.StatusCode.Should().Be(HttpStatusCode.OK, because: await purgeUser.Content.ReadAsStringAsync());

        (await _factory.ContactExistsAsync(Acme, contactId)).Should().BeFalse();
        _factory.GetUser(user.UserId.Value, Acme).Should().BeNull();
    }

    private static Task<HttpResponseMessage> PurgeContactAsync(HttpClient client, string contactId) =>
        client.PostAsync("/api/v1/admin/gdpr/purge", JsonBody($$"""{"contactId":"{{contactId}}","reason":"tenant audit access test"}"""));

    private static async Task<HttpResponseMessage> PurgeUserAsync(HttpClient client, User user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/gdpr/purge-user")
        {
            Content = JsonBody($$"""{"userId":"{{user.UserId.Value}}","reason":"tenant audit access test"}"""),
        };
        request.Headers.Add("X-Confirm-Purge", "true");
        return await client.SendAsync(request);
    }

    private async Task<int> PurgeNotificationCountAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<INotificationStore>();
        var list = await store.ListAsync(
            PartnerChild, _factory.PartnerChildAdmin.UserId.Value, unreadOnly: null, limit: 500, offset: 0, CancellationToken.None);
        return list.Count(n => n.Type == "gdpr.purge_completed");
    }

    // Raw JSON bodies, not reflection, so the class also runs with AOT_JSON_STRICT=true.
    private static StringContent JsonBody(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonDocument> OkJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: text);
        return JsonDocument.Parse(text);
    }

    /// <summary>Records every <see cref="PlatformEvent"/> published while it is alive.</summary>
    private sealed class EventCapture : IObserver<PlatformEvent>, IDisposable
    {
        private readonly List<PlatformEvent> _events = [];
        private readonly IDisposable _subscription;

        public EventCapture(PlatformEventBus bus) => _subscription = bus.Events.Subscribe(this);

        public List<PlatformEvent> Snapshot()
        {
            lock (_events)
                return _events.ToList();
        }

        public void OnNext(PlatformEvent value)
        {
            lock (_events)
                _events.Add(value);
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }

        public void Dispose() => _subscription.Dispose();
    }
}
