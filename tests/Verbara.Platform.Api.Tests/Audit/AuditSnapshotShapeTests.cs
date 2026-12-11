using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Api.Tests.Contacts;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Xunit;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// openspec <c>tenants-read-their-own-audit</c>, task 1.5 (design D12, spec <c>tenant-audit-access</c> "An audit
/// event's snapshot SHALL be recorded as structured data"): one writer of each kind performs its route, and the
/// event's <c>before</c>/<c>after</c> read back through <c>GET /admin/audit/events</c> and the legacy
/// <c>GET /admin/audit/{entityType}/{entityId}</c> is a JSON object (an array for a list of roles) carrying the
/// snapshot's named members, never the text of a runtime object. Everything goes through HTTP with raw JSON bodies,
/// so the class compiles against any shape of the audit types and runs with <c>AOT_JSON_STRICT=true</c>, where the
/// host serializes as the Native AOT image does.
/// </summary>
public sealed class AuditSnapshotShapeTests :
    IClassFixture<PlatformAdminApiFactory>,
    IClassFixture<UnifiedPlatformApiFactory>,
    IClassFixture<ContactWritesApiFactory>
{
    private const string EventsPath = "/api/v1/admin/audit/events";

    private readonly PlatformAdminApiFactory _host;
    private readonly UnifiedPlatformApiFactory _tenant;
    private readonly ContactWritesApiFactory _contacts;

    public AuditSnapshotShapeTests(
        PlatformAdminApiFactory host, UnifiedPlatformApiFactory tenant, ContactWritesApiFactory contacts)
    {
        _host = host;
        _tenant = tenant;
        _contacts = contacts;
    }

    [Fact]
    public async Task TenantCreated_ShouldRecordTheAfterSnapshotAsAnObject_WhenTheHostCreatesATenant()
    {
        var tenantId = "snap-" + Guid.NewGuid().ToString("N")[..8];
        using var client = _host.CreatePlatformAdminClient();

        using var create = await client.PostAsync("/api/management/tenants",
            Json($$"""{"tenantId":"{{tenantId}}","name":"SNAP-TENANT","type":2}"""));
        create.StatusCode.Should().Be(HttpStatusCode.Created, because: await create.Content.ReadAsStringAsync());

        var item = await SingleEventAsync(client, "tenant.created", tenantId, $"&tenantId={tenantId}");
        AuditBodies.TryMember(item, "before", out var before).Should().BeFalse(
            because: "a creation has no before snapshot ({0})", item);
        ShouldBeObject(AuditBodies.Member(item, "after"), ("tenantId", tenantId), ("name", "SNAP-TENANT"), ("type", "Customer"));
    }

    [Fact]
    public async Task TrunkCreatedAndUpdated_ShouldRecordObjectsWithTheTrunkFields_WhenTheTrunkIsRenamed()
    {
        using var client = _tenant.CreateAuthenticatedClient();
        var oldName = "snap-trunk-" + Guid.NewGuid().ToString("N")[..8];
        var newName = oldName + "-renamed";

        using var create = await client.PostAsync("/api/v1/admin/trunks", Json($$"""
            {"name":"{{oldName}}","type":"pjsip","isActive":true,"maxChannels":10,"transport":"transport-udp",
             "codecs":"ulaw","context":"from-trunk"}
            """));
        create.StatusCode.Should().Be(HttpStatusCode.Created, because: await create.Content.ReadAsStringAsync());
        var trunkId = AuditBodies.StringOf(JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement, "id")!;

        using var rename = await client.PutAsync($"/api/v1/admin/trunks/{trunkId}", Json($$"""{"name":"{{newName}}"}"""));
        rename.StatusCode.Should().Be(HttpStatusCode.OK, because: await rename.Content.ReadAsStringAsync());

        var created = await SingleEventAsync(client, "trunk.created", trunkId);
        ShouldBeObject(AuditBodies.Member(created, "after"), ("name", oldName), ("type", "Pjsip"), ("context", "from-trunk"));

        var updated = await SingleEventAsync(client, "trunk.updated", trunkId);
        ShouldBeObject(AuditBodies.Member(updated, "before"), ("name", oldName));
        ShouldBeObject(AuditBodies.Member(updated, "after"), ("name", newName));

        var history = await LegacyHistoryAsync(client, "trunk", trunkId);
        var legacyUpdate = history.Single(e => AuditBodies.StringOf(e, "action") == "trunk.updated");
        var changes = AuditBodies.Member(legacyUpdate, "changes");
        ShouldBeObject(AuditBodies.Member(changes, "before"), ("name", oldName));
        ShouldBeObject(AuditBodies.Member(changes, "after"), ("name", newName));
    }

    [Fact]
    public async Task UserRolesReplaced_ShouldRecordTheRolesAsAnArray_WhenAnAdministratorReplacesThem()
    {
        using var client = _tenant.CreateAuthenticatedClient();
        var userId = await SeedUserAsync(_tenant, UnifiedPlatformApiFactory.TestTenantId);

        using var replace = await client.PutAsync($"/api/v1/admin/users/{userId}/roles",
            Json("""{"roleIds":["supervisor"]}"""));
        replace.StatusCode.Should().Be(HttpStatusCode.OK, because: await replace.Content.ReadAsStringAsync());

        var item = await SingleEventAsync(client, "role.assigned", userId);
        AuditBodies.Member(item, "before").ValueKind.Should().Be(JsonValueKind.Array, because: "{0}", item);
        var after = AuditBodies.Member(item, "after");
        after.ValueKind.Should().Be(JsonValueKind.Array, because: "a list of roles is recorded as an array ({0})", item);
        var role = after.EnumerateArray().Should().ContainSingle().Subject;
        AuditBodies.StringOf(role, "roleId").Should().Be("supervisor");
        AuditBodies.StringOf(role, "userId").Should().Be(userId);

        var history = await LegacyHistoryAsync(client, "user", userId);
        var legacy = history.Single(e => AuditBodies.StringOf(e, "action") == "role.assigned");
        AuditBodies.Member(AuditBodies.Member(legacy, "changes"), "after").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public async Task SkillDeleted_ShouldRecordTheBeforeAsAnObjectWithItsName_WhenTheSkillIsDeleted()
    {
        using var client = _tenant.CreateAuthenticatedClient();
        var skill = "snap-skill-" + Guid.NewGuid().ToString("N")[..8];

        using var create = await client.PostAsync("/api/v1/admin/skills",
            Json($$"""{"name":"{{skill}}","category":"language","description":"snapshot"}"""));
        create.StatusCode.Should().Be(HttpStatusCode.Created, because: await create.Content.ReadAsStringAsync());
        using var delete = await client.DeleteAsync($"/api/v1/admin/skills/{skill}");
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent, because: await delete.Content.ReadAsStringAsync());

        var created = await SingleEventAsync(client, "skill.created", skill);
        ShouldBeObject(AuditBodies.Member(created, "after"), ("name", skill), ("category", "language"));

        var deleted = await SingleEventAsync(client, "skill.deleted", skill);
        ShouldBeObject(AuditBodies.Member(deleted, "before"), ("name", skill));
        AuditBodies.TryMember(deleted, "after", out _).Should().BeFalse(because: "a deletion has no after snapshot");

        var history = await LegacyHistoryAsync(client, "skill", skill);
        var legacy = history.Single(e => AuditBodies.StringOf(e, "action") == "skill.deleted");
        ShouldBeObject(AuditBodies.Member(AuditBodies.Member(legacy, "changes"), "before"), ("name", skill));
    }

    [Fact]
    public async Task ContactConsentChanged_ShouldRecordBothSidesAsObjects_WhenTheConsentChanges()
    {
        var contact = _contacts.SeedContact(new ChannelAddress(ChannelType.Voice, "+15559990077"));
        var admin = _contacts.NewUser(UserRole.Admin, "snapshot-consent-admin");
        using var client = _contacts.ClientFor(admin);
        var contactId = contact.ContactId.Value;

        using var update = await client.PutAsync($"/api/v1/contacts/{contactId}",
            Json("""{"channelConsent":{"Voice":true,"Email":false}}"""));
        update.StatusCode.Should().Be(HttpStatusCode.OK, because: await update.Content.ReadAsStringAsync());

        using var events = await client.GetAsync($"{EventsPath}?target={contactId}");
        var item = (await AuditBodies.ItemsAsync(events)).Should().ContainSingle().Subject;
        var before = AuditBodies.Member(item, "before");
        before.ValueKind.Should().Be(JsonValueKind.Object, because: "{0}", item);
        AuditBodies.Member(before, "doNotContact").ValueKind.Should().Be(JsonValueKind.False);
        var after = AuditBodies.Member(item, "after");
        after.ValueKind.Should().Be(JsonValueKind.Object, because: "{0}", item);
        var consent = AuditBodies.Member(after, "channelConsent");
        AuditBodies.Member(consent, "Voice").ValueKind.Should().Be(JsonValueKind.True);
        AuditBodies.Member(consent, "Email").ValueKind.Should().Be(JsonValueKind.False);

        var history = await LegacyHistoryAsync(client, ContactWritesApiFactory.ContactTargetType, contactId);
        var legacy = history.Should().ContainSingle().Subject;
        AuditBodies.Member(AuditBodies.Member(legacy, "changes"), "after").ValueKind.Should().Be(JsonValueKind.Object);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> SingleEventAsync(HttpClient client, string action, string target, string extra = "")
    {
        using var response = await client.GetAsync(
            $"{EventsPath}?actionPrefix={Uri.EscapeDataString(action)}&target={Uri.EscapeDataString(target)}{extra}");
        var items = await AuditBodies.ItemsAsync(response);
        return items.Should().ContainSingle(because: "one {0} event targets {1}", action, target).Subject;
    }

    private static async Task<IReadOnlyList<JsonElement>> LegacyHistoryAsync(HttpClient client, string entityType, string entityId)
    {
        using var response = await client.GetAsync($"/api/v1/admin/audit/{entityType}/{Uri.EscapeDataString(entityId)}");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: $"the legacy read must succeed ({text})");
        return AuditBodies.ArrayOf(text);
    }

    private static void ShouldBeObject(JsonElement snapshot, params (string Name, string Value)[] members)
    {
        snapshot.ValueKind.Should().Be(JsonValueKind.Object,
            because: "a snapshot is recorded as structured data, never as the text of a runtime object ({0})", snapshot);
        foreach (var (name, value) in members)
            AuditBodies.StringOf(snapshot, name).Should().Be(value, because: "member {0} of {1}", name, snapshot);
    }

    private static async Task<string> SeedUserAsync(UnifiedPlatformApiFactory factory, string tenantId)
    {
        var userId = EntityId.New();
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserStore>();
        await users.CreateAsync(new User
        {
            UserId = userId,
            TenantId = new TenantId(tenantId),
            Email = $"snapshot-{userId.Value}@test.internal",
            DisplayName = "Snapshot User",
            Role = UserRole.Agent,
            Status = UserStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        return userId.Value;
    }
}
