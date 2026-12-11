using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Platform.Api.Auth;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Auth;
using Verbara.Platform.Audit;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Storage.Postgres.Seeds;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Audit;

/// <summary>
/// The host for the tenant-audit-access suites (openspec <c>tenants-read-their-own-audit</c>): the host tenant, two
/// Customer tenants (<see cref="Acme"/>, <see cref="Globex"/>), a Partner (<see cref="Partner"/>) with one Customer
/// child (<see cref="PartnerChild"/>), their users, two management keys, and seeded audit and sign-in events in every
/// one of those tenants.
/// </summary>
/// <remarks>
/// <para>
/// Real JWTs minted by the host's <see cref="JwtTokenService"/> (<see cref="AccountStatusApiFactory"/>). Each user's
/// resolved permissions are its own (<see cref="GrantPermissions"/>), so a gate admits on the permission it names and
/// a role shortcut is visible as one.
/// </para>
/// <para>
/// A request carrying <see cref="NoTenantClaimHeader"/> authenticates through a test scheme as an <c>Admin</c> with no
/// <c>tid</c> or <c>tenant_id</c> claim: neither the host's JWTs nor its API keys can carry such a principal.
/// </para>
/// </remarks>
public sealed class TenantAuditAccessApiFactory : AccountStatusApiFactory
{
    public const string Host = PlatformTenantId;
    public const string Acme = "acme";
    public const string Globex = "globex";
    public const string Partner = "tra-partner";
    public const string PartnerChild = "tra-partner-child";

    /// <summary>The header that selects the test scheme's principal with no tenant claim.</summary>
    public const string NoTenantClaimHeader = "X-Test-Principal-Without-Tenant";

    /// <summary>The <c>platform:*</c> management key of the host tenant.</summary>
    public const string BlanketManagementKey = "tra-mgmt-key-blanket";

    /// <summary>A management key of the host tenant whose only scope is <c>platform:billing:view</c>.</summary>
    public const string BillingManagementKey = "tra-mgmt-key-billing";

    /// <summary>The audit action every seeded audit event of a tenant carries: <c>tra.seed.&lt;tenant&gt;</c>.</summary>
    public const string SeedActionPrefix = "tra.seed.";

    /// <summary>How many audit events and sign-in events each tenant is seeded with.</summary>
    public const int SeededPerTenant = 3;

    private const string NoTenantClaimScheme = "TenantAuditNoTenantClaim";

    private static readonly string[] s_tenants = [Host, Acme, Globex, Partner, PartnerChild];

    // The host's services, set before seeding: the factory's Services property would start the host a second time
    // from inside CreateHost.
    private IServiceProvider? _hostServices;

    private User _hostAdmin = null!;
    private User _hostAuditor = null!;
    private User _acmeAdmin = null!;
    private User _acmeAdminWithoutAuditPermissions = null!;
    private User _acmeSupervisor = null!;
    private User _acmeAgent = null!;
    private User _globexAdmin = null!;
    private User _partnerAdmin = null!;
    private User _partnerChildAdmin = null!;

    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> _grants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _seededEntryIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _seededSignInEventIds = new(StringComparer.Ordinal);

    public User HostAdmin => Started(() => _hostAdmin);

    /// <summary>A host-tenant user whose role is not <c>Admin</c> and whose custom role grants both audit permissions.</summary>
    public User HostAuditor => Started(() => _hostAuditor);

    public User AcmeAdmin => Started(() => _acmeAdmin);

    /// <summary>An <c>Admin</c>-role user of <see cref="Acme"/> whose resolved permissions hold neither audit permission.</summary>
    public User AcmeAdminWithoutAuditPermissions => Started(() => _acmeAdminWithoutAuditPermissions);

    /// <summary>A Supervisor of <see cref="Acme"/> whose role grants <c>system:audit:view</c> but not <c>system:audit:export</c>.</summary>
    public User AcmeSupervisor => Started(() => _acmeSupervisor);

    /// <summary>An Agent of <see cref="Acme"/> whose role grants neither audit permission.</summary>
    public User AcmeAgent => Started(() => _acmeAgent);

    public User GlobexAdmin => Started(() => _globexAdmin);

    public User PartnerAdmin => Started(() => _partnerAdmin);

    public User PartnerChildAdmin => Started(() => _partnerChildAdmin);

    /// <inheritdoc />
    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);

        services.RemoveAll<IUserRoleStore>();
        var roles = Substitute.For<IUserRoleStore>();
        roles.GetEffectivePermissionsAsync(Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(
                _grants.TryGetValue(GrantKey(call.ArgAt<TenantId>(0).Value, call.ArgAt<EntityId>(1).Value), out var set)
                    ? set
                    : (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal)));
        services.AddSingleton(roles);

        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, NoTenantClaimHandler>(NoTenantClaimScheme, _ => { });
        services.PostConfigure<PolicySchemeOptions>(AuthSchemeConfiguration.DynamicSelector, options =>
        {
            var inner = options.ForwardDefaultSelector;
            options.ForwardDefaultSelector = context =>
                context.Request.Headers.ContainsKey(NoTenantClaimHeader) ? NoTenantClaimScheme : inner?.Invoke(context);
        });
    }

    /// <inheritdoc />
    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        _hostServices = host.Services;
        Seed(host.Services);
        return host;
    }

    /// <summary>Sets the permissions <paramref name="user"/>'s role resolves to.</summary>
    public void GrantPermissions(User user, IEnumerable<string> permissions) =>
        _grants[GrantKey(user.TenantId.Value, user.UserId.Value)] = new HashSet<string>(permissions, StringComparer.Ordinal);

    /// <summary>The entry ids of the audit events seeded in <paramref name="tenantId"/>.</summary>
    public IReadOnlyList<string> SeededEntryIds(string tenantId) => _seededEntryIds[tenantId];

    /// <summary>The event ids of the sign-in events seeded in <paramref name="tenantId"/>.</summary>
    public IReadOnlyList<string> SeededSignInEventIds(string tenantId) => _seededSignInEventIds[tenantId];

    /// <summary>A client signed in as <paramref name="user"/> with an access token this host mints.</summary>
    public HttpClient ClientFor(User user, string? tenantHeader = null)
    {
        var client = CreateBearerClient(MintAccessToken(user));
        if (tenantHeader is not null)
            client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantHeader);
        return client;
    }

    /// <summary>A client presenting <paramref name="rawKey"/> as a bearer API key.</summary>
    public HttpClient ManagementKeyClient(string rawKey)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawKey);
        return client;
    }

    /// <summary>A client whose principal is an <c>Admin</c> with no tenant claim, sending <paramref name="tenantHeader"/>.</summary>
    public HttpClient NoTenantClaimClient(string tenantHeader = Acme)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(NoTenantClaimHeader, "1");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantHeader);
        return client;
    }

    /// <summary>
    /// A client presenting an impersonation token for <paramref name="targetTenantId"/> minted on behalf of
    /// <paramref name="impersonator"/>, carrying exactly <paramref name="permissions"/>, and sending the target in
    /// <c>X-Tenant-Id</c> as the console does during an impersonation.
    /// </summary>
    public HttpClient ImpersonationClient(
        User impersonator, string targetTenantId, IEnumerable<string> permissions, bool readOnly = false)
    {
        using var scope = Sp.CreateScope();
        var (token, _, _) = scope.ServiceProvider.GetRequiredService<JwtTokenService>().GenerateImpersonationTokenAsync(
            impersonator,
            targetTenantId,
            new HashSet<string>(permissions, StringComparer.Ordinal),
            readOnly,
            impersonationSessionId: Guid.NewGuid().ToString("N")).GetAwaiter().GetResult();
        var client = CreateBearerClient(token);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", targetTenantId);
        return client;
    }

    /// <summary>Saves one audit event in <paramref name="tenantId"/> and returns its entry id.</summary>
    public async Task<string> SeedAuditAsync(
        string tenantId, string action, string? targetType = null, string? targetId = null, AuditChanges? changes = null)
    {
        var entryId = EntityId.New();
        using var scope = Sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IAuditStore>().SaveAsync(new AuditEntry
        {
            EntryId = entryId,
            TenantId = new TenantId(tenantId),
            Action = action,
            Category = "admin",
            Severity = "info",
            ActorId = $"actor-{tenantId}",
            ActorType = "user",
            TargetType = targetType,
            TargetId = targetId,
            Changes = changes,
            OccurredAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        return entryId.Value;
    }

    /// <summary>Saves one sign-in event of <paramref name="userId"/> in <paramref name="tenantId"/> and returns its id.</summary>
    public async Task<string> SeedSignInEventAsync(string tenantId, string userId)
    {
        var eventId = $"tra-signin-{tenantId}-{Guid.NewGuid():N}";
        using var scope = Sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IAuthEventStore>().SaveAsync(new AuthEvent
        {
            EventId = eventId,
            TenantId = tenantId,
            UserId = userId,
            EventType = AuthEventTypes.LoginSuccess,
            IpAddress = "10.0.0.1",
            UserAgent = "tenant-audit-access-test",
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        return eventId;
    }

    /// <summary>A new contact of <paramref name="tenantId"/>, with one audit event targeting it; returns both ids.</summary>
    public async Task<(string ContactId, string AuditEntryId)> NewContactWithAuditAsync(string tenantId)
    {
        var contact = new Contact
        {
            ContactId = EntityId.New(),
            TenantId = new TenantId(tenantId),
            FirstName = "Tra",
            LastName = tenantId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        using (var scope = Sp.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IContactStore>().SaveAsync(contact, CancellationToken.None);

        var entryId = await SeedAuditAsync(
            tenantId, $"tra.contact.{tenantId}", targetType: "Contact", targetId: contact.ContactId.Value);
        return (contact.ContactId.Value, entryId);
    }

    /// <summary>Whether <paramref name="contactId"/> still exists in <paramref name="tenantId"/>.</summary>
    public async Task<bool> ContactExistsAsync(string tenantId, string contactId)
    {
        using var scope = Sp.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IContactStore>()
            .GetByIdAsync(new TenantId(tenantId), EntityId.From(contactId), CancellationToken.None) is not null;
    }

    /// <summary>A new Active Agent of <paramref name="tenantId"/> with one seeded sign-in event and one refresh token.</summary>
    public async Task<User> NewUserWithSessionAsync(string tenantId)
    {
        var user = CreateUser($"tra-user-{tenantId}-{Guid.NewGuid():N}", tenantId, UserRole.Agent);
        await SeedSignInEventAsync(tenantId, user.UserId.Value);
        await Sp.GetRequiredService<RefreshTokenService>()
            .GenerateAsync(user.UserId.Value, tenantId, "10.0.0.1", "test", CancellationToken.None);
        return user;
    }

    /// <summary>The refresh tokens of <paramref name="user"/> still active.</summary>
    public Task<IReadOnlyList<RefreshToken>> ActiveRefreshTokensAsync(User user) =>
        Sp.GetRequiredService<IRefreshTokenStore>()
            .GetActiveByUserAsync(user.TenantId.Value, user.UserId.Value, CancellationToken.None);

    /// <summary>The audit entries of <paramref name="tenantId"/> whose action is <paramref name="action"/>.</summary>
    public async Task<IReadOnlyList<AuditEntry>> AuditEntriesAsync(string tenantId, string action)
    {
        using var scope = Sp.CreateScope();
        var page = await scope.ServiceProvider.GetRequiredService<IAuditStore>().SearchAsync(
            new TenantId(tenantId), new AuditQuery(Action: action, Page: 1, PageSize: 500), CancellationToken.None);
        return page.Items;
    }

    private void Seed(IServiceProvider services)
    {
        using (var scope = services.CreateScope())
        {
            var tenants = scope.ServiceProvider.GetRequiredService<ITenantStore>();
            UpsertTenant(tenants, Acme, TenantType.Customer, Host, plan: TenantPlan.Pro);
            UpsertTenant(tenants, Globex, TenantType.Customer, Host, plan: null);
            UpsertTenant(tenants, Partner, TenantType.Partner, Host, plan: null);
            UpsertTenant(tenants, PartnerChild, TenantType.Customer, Partner, plan: null);

            var keys = scope.ServiceProvider.GetRequiredService<IApiKeyStore>();
            SaveManagementKey(keys, BlanketManagementKey, "platform:*");
            SaveManagementKey(keys, BillingManagementKey, "platform:billing:view");
        }

        foreach (var tenantId in new[] { Globex, Partner, PartnerChild })
            AuthenticatedPlatformApiFactory.SeedEnterpriseFeatureGate(services, tenantId);

        var admin = Template("admin");
        var withoutAudit = admin.Where(p => p is not (PlatformAdminPermissions.AuditView or PlatformAdminPermissions.AuditExport));

        using (var scope = Sp.CreateScope())
        {
            _hostAdmin = scope.ServiceProvider.GetRequiredService<IUserStore>()
                .GetByIdAsync(new TenantId(Host), EntityId.From(PlatformAdminUserId), CancellationToken.None)
                .GetAwaiter().GetResult()!;
        }

        GrantPermissions(HostAdmin, admin);
        _hostAuditor = NewUser(Host, "auditor", UserRole.Supervisor,
            [PlatformAdminPermissions.AuditView, PlatformAdminPermissions.AuditExport]);
        _acmeAdmin = NewUser(Acme, "admin", UserRole.Admin, admin);
        _acmeAdminWithoutAuditPermissions = NewUser(Acme, "admin-no-audit", UserRole.Admin, withoutAudit);
        _acmeSupervisor = NewUser(Acme, "supervisor", UserRole.Supervisor,
            [.. Template("supervisor"), PlatformAdminPermissions.AuditView]);
        _acmeAgent = NewUser(Acme, "agent", UserRole.Agent, Template("agent"));
        _globexAdmin = NewUser(Globex, "admin", UserRole.Admin, admin);
        _partnerAdmin = NewUser(Partner, "admin", UserRole.Admin, [.. admin, "platform:tenant:impersonate"]);
        _partnerChildAdmin = NewUser(PartnerChild, "admin", UserRole.Admin, admin);

        foreach (var tenantId in s_tenants)
        {
            var entryIds = new List<string>();
            var signInIds = new List<string>();
            for (var i = 0; i < SeededPerTenant; i++)
            {
                entryIds.Add(SeedAuditAsync(tenantId, SeedActionPrefix + tenantId, targetType: "User",
                    targetId: $"tra-subject-{tenantId}").GetAwaiter().GetResult());
                signInIds.Add(SeedSignInEventAsync(tenantId, $"tra-subject-{tenantId}").GetAwaiter().GetResult());
            }

            _seededEntryIds[tenantId] = entryIds;
            _seededSignInEventIds[tenantId] = signInIds;
        }
    }

    private IServiceProvider Sp => _hostServices ?? Services;

    /// <summary>What <paramref name="value"/> reads, once the host (which seeds it) has started.</summary>
    private T Started<T>(Func<T> value)
    {
        if (_hostServices is null)
            _ = Services;
        return value();
    }

    private User NewUser(string tenantId, string name, UserRole role, IEnumerable<string> permissions)
    {
        var user = CreateUser($"tra-{tenantId}-{name}", tenantId, role);
        GrantPermissions(user, permissions);
        return user;
    }

    private User CreateUser(string userId, string tenantId, UserRole role)
    {
        var user = new User
        {
            UserId = EntityId.From(userId),
            TenantId = new TenantId(tenantId),
            Email = $"{userId}@tenant-audit.test",
            DisplayName = userId,
            Role = role,
            Status = UserStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        using var scope = Sp.CreateScope();
        scope.ServiceProvider.GetRequiredService<IUserStore>().CreateAsync(user, CancellationToken.None).GetAwaiter().GetResult();
        return user;
    }

    private static IReadOnlyList<string> Template(string templateId) => RoleTemplateSeeder.GetTemplatePermissions(templateId);

    private static string GrantKey(string tenantId, string userId) => $"{tenantId}\u0000{userId}";

    private static void UpsertTenant(ITenantStore store, string tenantId, TenantType type, string parent, TenantPlan? plan) =>
        store.UpsertAsync(new Tenant
        {
            TenantId = tenantId,
            Name = tenantId,
            Status = TenantStatus.Active,
            Type = type,
            ParentTenantId = parent,
            Metadata = plan is { } p
                ? new Dictionary<string, string> { ["Plan"] = p.ToString() }
                : new Dictionary<string, string>(),
        }).AsTask().GetAwaiter().GetResult();

    private static void SaveManagementKey(IApiKeyStore store, string rawKey, string scope) =>
        store.SaveAsync(new ApiKey
        {
            KeyId = EntityId.From($"{rawKey}-id"),
            TenantId = new TenantId(Host),
            Name = rawKey,
            HashedKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey))),
            Scopes = [scope],
            KeyType = ApiKeyType.Management,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>An <c>Admin</c> whose credentials carry no <c>tid</c> or <c>tenant_id</c> claim.</summary>
    private sealed class NoTenantClaimHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Role, nameof(UserRole.Admin))], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
