using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Verbara.Platform.Api.Auth;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Auth;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Api.Tests.PartnerChannel;
using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Pro.MultiTenant;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Verbara.Platform.Api.Tests.Endpoints.AuthAdmin;

/// <summary>
/// The tenant setting <c>oidcTrustEmailWithoutVerifiedClaim</c> on the five routes that read and change a tenant's
/// OIDC settings (Platform/ADR-0056): it is off by default, it belongs to the configured provider, a request that
/// fails changes nothing, and every change of the stored value is audited. Runs through the real host over the
/// cached in-memory stores; each test has a Partner, a customer and their administrators of its own.
/// </summary>
public sealed class OidcEmailTrustSettingTests(OidcEmailTrustSettingTests.Factory factory)
    : IClassFixture<OidcEmailTrustSettingTests.Factory>, IAsyncLifetime
{
    private const string Setting = "oidcTrustEmailWithoutVerifiedClaim";
    private const string Enabled = "auth.oidc_email_trust.enabled";
    private const string Disabled = "auth.oidc_email_trust.disabled";
    private const string ProviderA = "https://idp-a.example";
    private const string ProviderB = "https://idp-b.example";

    private readonly string _partner = $"trust-p-{Guid.NewGuid():N}";
    private readonly string _customer = $"trust-c-{Guid.NewGuid():N}";

    public enum Route
    {
        AuthConfig,
        TenantSettings,
        ManagementSettings,
        PartnerSettings,
        PartnerCustomerSettings,
    }

    public static TheoryData<Route> AllRoutes => new(Enum.GetValues<Route>());

    /// <summary>The routes that carry the OIDC settings in an <c>auth</c> section.</summary>
    public static TheoryData<Route> SettingsRoutes => new(Enum.GetValues<Route>().Where(r => r != Route.AuthConfig));

    public async Task InitializeAsync()
    {
        await PartnerChannelTestKit.SeedTenantAsync(
            factory.Services, _partner, TenantType.Partner, AccountStatusApiFactory.PlatformTenantId, TenantPlan.Enterprise);
        await PartnerChannelTestKit.SeedTenantAsync(
            factory.Services, _customer, TenantType.Customer, _partner, TenantPlan.Pro);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // --- The field on every route ---

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Get_ShouldReturnFalse_WhenTheTenantHasNoStoredSettings(Route route)
    {
        using var client = AdminClient(route);

        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Get_ShouldReturnFalse_WhenTheStoredSettingsNeverNamedIt(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA });

        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldStoreTheSettingAndNothingElse_WhenItIsTurnedOn(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, ["oidcEnabled"] = true, ["lockoutThreshold"] = 7 });
        var before = await ReadAsync(client, route);

        var answer = await SucceedAsync(client, route, new() { [Setting] = true });

        answer[Setting]!.GetValue<bool>().Should().BeTrue();
        var after = await ReadAsync(client, route);
        after[Setting]!.GetValue<bool>().Should().BeTrue();
        WithoutTheSetting(after).Should().Be(WithoutTheSetting(before));
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldKeepTheSetting_WhenTheRequestDoesNotNameItOrSendsNull(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { [Setting] = true });

        await SucceedAsync(client, route, new() { ["lockoutThreshold"] = 7 });
        await SucceedAsync(client, route, new() { ["lockoutThreshold"] = 8, [Setting] = null });

        var stored = await ReadAsync(client, route);
        stored[Setting]!.GetValue<bool>().Should().BeTrue();
        stored["lockoutThreshold"]!.GetValue<int>().Should().Be(8);
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldReturn403AndStoreNothing_WhenTheCallerIsAnAgent(Route route)
    {
        using var agent = Client(route, UserRole.Agent, out _);

        using var response = await PutAsync(agent, route, new() { [Setting] = true });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var admin = AdminClient(route);
        (await ReadAsync(admin, route))[Setting]!.GetValue<bool>().Should().BeFalse();
    }

    // --- The setting belongs to the provider ---

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldTurnTheSettingOff_WhenOnlyTheProviderAddressChanges(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });

        var answer = await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderB });

        answer[Setting]!.GetValue<bool>().Should().BeFalse();
        var stored = await ReadAsync(client, route);
        stored[Setting]!.GetValue<bool>().Should().BeFalse();
        stored["oidcAuthority"]!.GetValue<string>().Should().Be(ProviderB);
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldKeepTheSetting_WhenTheSameProviderIsSentWithATrailingSlash(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });

        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA + "/", ["oidcClientId"] = "another-client" });

        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldTurnTheSettingOffUntilItIsSentAgain_WhenTheWholeObjectComesBackWithAnotherProvider(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });
        var whole = (await ReadAsync(client, route)).ToDictionary(p => p.Key, p => (object?)p.Value?.DeepClone());
        whole[Setting].Should().NotBeNull();
        whole["oidcAuthority"] = ProviderB;

        (await SucceedAsync(client, route, whole))[Setting]!.GetValue<bool>().Should().BeFalse();
        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeFalse();

        (await SucceedAsync(client, route, new() { [Setting] = true }))[Setting]!.GetValue<bool>().Should().BeTrue();
        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldTurnTheSettingOn_WhenTheFirstProviderComesInTheSameRequest(Route route)
    {
        using var client = AdminClient(route);

        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });

        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeTrue();
    }

    // --- A request that fails changes nothing ---

    [Theory]
    [MemberData(nameof(SettingsRoutes))]
    public async Task Put_ShouldLeaveTheSettingOffForTheNextReadAndSave_WhenTheRequestIsRefused(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA });
        await ReadAsync(client, route);

        using (var refused = await PutAsync(client, route, new() { [Setting] = true, ["ipAllowlistEnabled"] = true }))
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeFalse();
        await SucceedAsync(client, route, new() { ["lockoutThreshold"] = 7 });
        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeFalse();
        (await TrustEntriesAsync(route)).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldLeaveTheSettingOffForTheNextRead_WhenTheSaveFails(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA });
        await ReadAsync(client, route);

        factory.FailingSaves[Target(route)] = true;
        using (var failed = await PutAsync(client, route, new() { [Setting] = true }))
            failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        factory.FailingSaves.Clear();

        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeFalse();
        (await TrustEntriesAsync(route)).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(SettingsRoutes))]
    public async Task Put_ShouldLeaveTheCapacityDefaultsAsTheyWere_WhenTheirSaveFails(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA });
        await ReadAsync(client, route);

        factory.FailingSaves[Target(route)] = true;
        using (var failed = await client.PutAsJsonAsync(Url(route), new { operational = new { maxChatDefault = 9 } }))
            failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        factory.FailingSaves.Clear();

        var settings = JsonNode.Parse(await client.GetStringAsync(Url(route)))!;
        settings["operational"]!["maxChatDefault"]!.GetValue<int>().Should().Be(3);
    }

    // --- Audit ---

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldRecordOneEntryPerChange_WhenTheSettingIsTurnedOnAndOff(Route route)
    {
        using var client = Client(route, UserRole.Admin, out var actor);

        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });
        var on = (await TrustEntriesAsync(route)).Should().ContainSingle().Subject;
        await SucceedAsync(client, route, new() { [Setting] = false });

        AssertEntry(on, Enabled, "warning", route, actor, "user", ProviderA);
        var entries = await TrustEntriesAsync(route);
        entries.Should().HaveCount(2);
        AssertEntry(entries.Single(e => e.EntryId != on.EntryId), Disabled, "info", route, actor, "user", ProviderA);
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldRecordOneDisabledEntry_WhenAnotherProviderTurnsTheSettingOff(Route route)
    {
        using var client = Client(route, UserRole.Admin, out var actor);
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });

        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderB });

        var entries = await TrustEntriesAsync(route);
        entries.Should().HaveCount(2);
        AssertEntry(entries.Single(e => e.Action == Disabled), Disabled, "info", route, actor, "user", ProviderB);
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldRecordNothing_WhenTheStoredValueDoesNotChange(Route route)
    {
        using var client = AdminClient(route);
        await SucceedAsync(client, route, new() { [Setting] = false });
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA });
        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderB, [Setting] = false });
        (await TrustEntriesAsync(route)).Should().BeEmpty();

        await SucceedAsync(client, route, new() { [Setting] = true });
        await SucceedAsync(client, route, new() { [Setting] = true });
        await SucceedAsync(client, route, new() { ["lockoutThreshold"] = 7 });

        (await TrustEntriesAsync(route)).Should().ContainSingle();
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldNameTheKey_WhenAnApiKeyBoundToNoUserChangesTheSetting(Route route)
    {
        using var client = await KeyClientAsync(route, owner: null, out var keyId);

        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });

        var entry = (await TrustEntriesAsync(route)).Should().ContainSingle().Subject;
        AssertEntry(entry, Enabled, "warning", route, keyId, "api_key", ProviderA);
    }

    [Fact]
    public async Task Put_ShouldNameTheOwner_WhenAnApiKeyBoundToAUserChangesTheSetting()
    {
        using var ownerClient = Client(Route.AuthConfig, UserRole.Admin, out var owner);
        using var client = await KeyClientAsync(Route.AuthConfig, owner, out _);

        await SucceedAsync(client, Route.AuthConfig, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });

        var entry = (await TrustEntriesAsync(Route.AuthConfig)).Should().ContainSingle().Subject;
        AssertEntry(entry, Enabled, "warning", Route.AuthConfig, owner, "user", ProviderA);
    }

    [Theory]
    [InlineData(Route.AuthConfig)]
    [InlineData(Route.TenantSettings)]
    public async Task Put_ShouldNameTheImpersonatorsTenantAndSession_WhenAnImpersonatedAdminChangesTheSetting(Route route)
    {
        var admin = factory.SaveUser($"host-admin-{Guid.NewGuid():N}", AccountStatusApiFactory.PlatformTenantId, UserRole.Admin, UserStatus.Active);
        var (token, _, _) = await factory.Services.GetRequiredService<JwtTokenService>().GenerateImpersonationTokenAsync(
            admin, Home(route), new HashSet<string>(StringComparer.Ordinal), impersonationSessionId: "session-1");
        using var client = factory.CreateBearerClient(token);

        await SucceedAsync(client, route, new() { ["oidcAuthority"] = ProviderA, [Setting] = true });

        var entry = (await TrustEntriesAsync(route)).Should().ContainSingle().Subject;
        AssertEntry(entry, Enabled, "warning", route, admin.UserId.Value, "user", ProviderA);
        entry.Metadata.Should().Contain("impersonator_id", admin.UserId.Value)
            .And.Contain("impersonator_tenant", AccountStatusApiFactory.PlatformTenantId)
            .And.Contain("impersonation_session_id", "session-1");
    }

    [Theory]
    [MemberData(nameof(SettingsRoutes))]
    public async Task Put_ShouldRecordTheChange_WhenTheCapacityLimitsAreRefusedAfterTheSave(Route route)
    {
        using var client = AdminClient(route);

        using (var refused = await client.PutAsJsonAsync(Url(route), new
        {
            auth = new Dictionary<string, object?> { [Setting] = true },
            operational = new { maxVoiceDefault = 2 },
        }))
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeTrue("the auth section was saved first");
        (await TrustEntriesAsync(route)).Should().ContainSingle(e => e.Action == Enabled);
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Put_ShouldSucceedAndLogAnError_WhenTheAuditWriteFails(Route route)
    {
        using var client = AdminClient(route);
        factory.FailingAudits[Target(route)] = true;

        var answer = await SucceedAsync(client, route, new() { [Setting] = true });

        factory.FailingAudits.Clear();
        answer[Setting]!.GetValue<bool>().Should().BeTrue();
        (await ReadAsync(client, route))[Setting]!.GetValue<bool>().Should().BeTrue();
        factory.Logs.RecordsContaining(Target(route)).Should().ContainSingle(r => r.Level == LogLevel.Error)
            .Which.Exception.Should().Contain(Factory.AuditFailure);
    }

    // --- Helpers ---

    private static void AssertEntry(
        AuditEntry entry, string action, string severity, string target, string actorId, string actorType, string provider)
    {
        (entry.Category, entry.Action, entry.Severity).Should().Be(("auth", action, severity));
        (entry.ActorId, entry.ActorType).Should().Be((actorId, actorType));
        (entry.TenantId.Value, entry.TargetId, entry.TargetType).Should().Be((target, target, "Tenant"));
        entry.Metadata.Should().Contain("oidc_authority", provider);
    }

    private void AssertEntry(
        AuditEntry entry, string action, string severity, Route route, string actorId, string actorType, string provider) =>
        AssertEntry(entry, action, severity, Target(route), actorId, actorType, provider);

    private async Task<IReadOnlyList<AuditEntry>> TrustEntriesAsync(Route route)
    {
        var store = factory.Services.GetRequiredService<IAuditStore>();
        var all = await store.SearchAsync(
            new TenantId(Target(route)), new AuditQuery(Page: 1, PageSize: 200), CancellationToken.None);
        return [.. all.Items.Where(e => e.Action.StartsWith("auth.oidc_email_trust.", StringComparison.Ordinal))];
    }

    /// <summary>The tenant whose settings <paramref name="route"/> changes.</summary>
    private string Target(Route route) => route == Route.PartnerSettings ? _partner : _customer;

    /// <summary>The tenant of a caller that <paramref name="route"/> accepts.</summary>
    private string Home(Route route) => route switch
    {
        Route.AuthConfig or Route.TenantSettings => _customer,
        Route.ManagementSettings => AccountStatusApiFactory.PlatformTenantId,
        _ => _partner,
    };

    private string Url(Route route) => route switch
    {
        Route.AuthConfig => "/api/v1/admin/auth/config",
        Route.TenantSettings => "/api/v1/admin/tenant/settings",
        Route.ManagementSettings => $"/api/v1/management/tenants/{_customer}/settings",
        Route.PartnerSettings => "/api/v1/partner/settings",
        _ => $"/api/v1/partner/customers/{_customer}/settings",
    };

    private HttpClient AdminClient(Route route) => Client(route, UserRole.Admin, out _);

    private HttpClient Client(Route route, UserRole role, out string userId)
    {
        userId = $"{role}-{Guid.NewGuid():N}";
        var user = factory.SaveUser(userId, Home(route), role, UserStatus.Active);
        return factory.CreateBearerClient(factory.MintAccessToken(user));
    }

    private Task<HttpClient> KeyClientAsync(Route route, string? owner, out string keyId)
    {
        keyId = $"key-{Guid.NewGuid():N}";
        return CreateAsync(keyId);

        async Task<HttpClient> CreateAsync(string id)
        {
            var secret = $"secret-{Guid.NewGuid():N}";
            await factory.Services.GetRequiredService<IApiKeyStore>().SaveAsync(new ApiKey
            {
                KeyId = EntityId.From(id),
                TenantId = new TenantId(Home(route)),
                Name = "settings key",
                HashedKey = ApiKeyAuthenticationHandler.HashKey(secret),
                Scopes = ["platform:*"],
                KeyType = owner is null ? ApiKeyType.Management : ApiKeyType.Standard,
                UserId = owner is null ? null : EntityId.From(owner),
                CreatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None);
            return factory.CreateBearerClient(secret);
        }
    }

    private Task<HttpResponseMessage> PutAsync(HttpClient client, Route route, Dictionary<string, object?> fields) =>
        route == Route.AuthConfig
            ? client.PutAsJsonAsync(Url(route), fields)
            : client.PutAsJsonAsync(Url(route), new { auth = fields });

    /// <summary>Sends <paramref name="fields"/>, expects 200 and returns the OIDC settings of the answer.</summary>
    private async Task<JsonObject> SucceedAsync(HttpClient client, Route route, Dictionary<string, object?> fields)
    {
        using var response = await PutAsync(client, route, fields);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return AuthSection(route, body);
    }

    private async Task<JsonObject> ReadAsync(HttpClient client, Route route)
    {
        using var response = await client.GetAsync(Url(route));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var settings = AuthSection(route, body);
        settings.ContainsKey(Setting).Should().BeTrue($"every read returns the field: {body}");
        return settings;
    }

    private static JsonObject AuthSection(Route route, string body)
    {
        var root = JsonNode.Parse(body)!;
        return (route == Route.AuthConfig ? root : root["auth"]!).AsObject();
    }

    private static string WithoutTheSetting(JsonObject settings)
    {
        var rest = settings.DeepClone().AsObject();
        rest.Remove(Setting);
        rest.Remove("updatedAt");
        return rest.ToJsonString();
    }

    /// <summary>The host, with saves of the settings and audit writes that fail for the tenants a test names.</summary>
    public sealed class Factory : AccountStatusApiFactory
    {
        internal const string AuditFailure = "the audit store is down";

        internal ConcurrentDictionary<string, bool> FailingSaves { get; } = new();

        internal ConcurrentDictionary<string, bool> FailingAudits { get; } = new();

        internal LogRecordCapture Logs { get; } = new();

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddLogging(logging => logging.AddProvider(Logs));

            Remove(services, d => d.ServiceType == typeof(IUserRoleStore));
            var roles = Substitute.For<IUserRoleStore>();
            roles.GetEffectivePermissionsAsync(Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult<IReadOnlySet<string>>(
                    ci.ArgAt<EntityId>(1).Value.StartsWith(nameof(UserRole.Agent), StringComparison.Ordinal)
                        ? new HashSet<string>(StringComparer.Ordinal)
                        : new HashSet<string>(StringComparer.Ordinal)
                        {
                            "partner:settings:view", "partner:settings:manage", "partner:customer:manage",
                        }));
            services.AddSingleton(roles);

            Remove(services, d => d.IsKeyedService && d.ServiceType == typeof(ITenantAuthConfigStore));
            services.AddKeyedSingleton<ITenantAuthConfigStore>(
                AuthHotpathCacheKeys.TenantAuthConfigStoreInner, new FailableStore(FailingSaves));

            Remove(services, d => d.ServiceType == typeof(IAuditService));
            services.AddSingleton<IAuditService>(sp => new FailableAudit(
                new DefaultAuditService(sp.GetRequiredService<IAuditStore>(), sp.GetRequiredService<IClock>()), FailingAudits));
        }

        private static void Remove(IServiceCollection services, Func<ServiceDescriptor, bool> match)
        {
            foreach (var descriptor in services.Where(match).ToList())
                services.Remove(descriptor);
        }
    }

    private sealed class FailableStore(ConcurrentDictionary<string, bool> failing) : ITenantAuthConfigStore
    {
        private readonly InMemoryTenantAuthConfigStore _inner = new();

        public Task<TenantAuthConfig?> GetAsync(string tenantId, CancellationToken ct) => _inner.GetAsync(tenantId, ct);

        public Task SaveAsync(TenantAuthConfig config, CancellationToken ct) =>
            failing.ContainsKey(config.TenantId)
                ? Task.FromException(new IOException("the settings store is down"))
                : _inner.SaveAsync(config, ct);
    }

    private sealed class FailableAudit(IAuditService inner, ConcurrentDictionary<string, bool> failing) : IAuditService
    {
        public Task RecordAsync(
            TenantId tenantId, string category, string action, string severity, string actorId, string actorType,
            string? targetId = null, string? targetType = null, Guid? correlationId = null, AuditChanges? changes = null,
            IReadOnlyDictionary<string, string>? metadata = null, DateTimeOffset? retainUntil = null,
            CancellationToken ct = default) =>
            failing.ContainsKey(tenantId.Value)
                ? Task.FromException(new InvalidOperationException(Factory.AuditFailure))
                : inner.RecordAsync(tenantId, category, action, severity, actorId, actorType, targetId, targetType,
                    correlationId, changes, metadata, retainUntil, ct);

#pragma warning disable CS0618 // the interface's obsolete member, forwarded
        public Task LogAsync(
            TenantId tenantId, string action, string entityType, string entityId, string? performedBy = null,
            IReadOnlyDictionary<string, string>? details = null, CancellationToken ct = default) =>
            inner.LogAsync(tenantId, action, entityType, entityId, performedBy, details, ct);
#pragma warning restore CS0618
    }
}
