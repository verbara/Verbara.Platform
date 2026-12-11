using System.Security.Claims;
using Verbara.Platform.Api.Auth;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Sdk.Pro.MultiTenant;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using NSubstitute;
using Xunit;

namespace Verbara.Platform.Api.Tests.Auth;

/// <summary>
/// <see cref="TenantPermissionAuthorizationHandler"/>: the permission gate any tenant type may pass (openspec
/// <c>tenants-read-their-own-audit</c>, design D1). A management key passes on a matching scope only, an
/// impersonation token on a minted permission and a host-tenant impersonator only, anyone else on the
/// <c>Admin</c>/<c>SystemAdmin</c> role or the permission resolved in its own tenant.
/// </summary>
public sealed class TenantPermissionAuthorizationHandlerTests
{
    private const string Permission = "system:audit:view";
    private const string HostTenantId = "platform";
    private const string PartnerTenantId = "partner";
    private const string CustomerTenantId = "acme";

    private readonly IUserRoleStore _roles = Substitute.For<IUserRoleStore>();
    private readonly ITenantStore _tenants = Substitute.For<ITenantStore>();
    private readonly TenantPermissionAuthorizationHandler _sut;

    public TenantPermissionAuthorizationHandlerTests()
    {
        _tenants.GetAsync(HostTenantId, Arg.Any<CancellationToken>()).Returns(Tenant(HostTenantId, TenantType.Platform));
        _tenants.GetAsync(PartnerTenantId, Arg.Any<CancellationToken>()).Returns(Tenant(PartnerTenantId, TenantType.Partner));
        _tenants.GetAsync(CustomerTenantId, Arg.Any<CancellationToken>()).Returns(Tenant(CustomerTenantId, TenantType.Customer));
        _roles.GetEffectivePermissionsAsync(Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.Ordinal));
        _sut = new TenantPermissionAuthorizationHandler(_tenants, new PermissionResolver(_roles));
    }

    // ─── Management keys ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(Permission)]
    [InlineData("platform:*")]
    [InlineData("system:*")]
    [InlineData("system:audit:*")]
    public async Task HandleAsync_ShouldSucceed_WhenManagementKeyScopeMatches(string scope)
    {
        (await HandleAsync(ManagementKey(scope))).Should().BeTrue();
    }

    [Theory]
    [InlineData("platform:billing:view")]
    [InlineData("system:audit:export")]
    [InlineData("platform:tenant:*")]
    public async Task HandleAsync_ShouldNotSucceed_WhenManagementKeyScopeDoesNotMatch(string scope)
    {
        (await HandleAsync(ManagementKey(scope))).Should().BeFalse(
            because: "a management key's Admin role never admits it on its own (ADR-0019 scope-aware keys)");
    }

    [Fact]
    public async Task HandleAsync_ShouldNotSucceed_WhenManagementKeyHasNoScope()
    {
        (await HandleAsync(ManagementKey())).Should().BeFalse();
    }

    // ─── Impersonation tokens ────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_ShouldSucceed_WhenHostImpersonationCarriesTheMintedPermission(bool readOnly)
    {
        (await HandleAsync(Impersonation(HostTenantId, readOnly, Permission))).Should().BeTrue();
    }

    [Fact]
    public async Task HandleAsync_ShouldNotSucceed_WhenHostImpersonationLacksTheMintedPermission()
    {
        _roles.GetEffectivePermissionsAsync(Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.Ordinal) { Permission });

        (await HandleAsync(Impersonation(HostTenantId, readOnly: false, "contacts:contact:view"))).Should().BeFalse(
            because: "an impersonation token passes only on what was minted into it, never on its Admin role or a role lookup");
        await _roles.DidNotReceiveWithAnyArgs().GetEffectivePermissionsAsync(default, default, default);
    }

    [Fact]
    public async Task HandleAsync_ShouldNotSucceed_WhenAPartnerImpersonatesItsChildWhateverTheTokenCarries()
    {
        (await HandleAsync(Impersonation(PartnerTenantId, readOnly: false, Permission, "system:audit:export"))).Should().BeFalse(
            because: "only the host tenant crosses tenants, impersonation included (owner ruling (a))");
    }

    [Fact]
    public async Task HandleAsync_ShouldNotSucceed_WhenTheImpersonatorTenantIsUnknownOrMissing()
    {
        (await HandleAsync(Impersonation("vanished", readOnly: false, Permission))).Should().BeFalse();
        (await HandleAsync(Impersonation(impersonatorTenant: null, readOnly: false, Permission))).Should().BeFalse();
    }

    // ─── Users ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(HostTenantId, "Admin")]
    [InlineData(PartnerTenantId, "Admin")]
    [InlineData(CustomerTenantId, "Admin")]
    [InlineData(CustomerTenantId, "SystemAdmin")]
    public async Task HandleAsync_ShouldSucceed_WhenUserHasTheAdminRoleWithoutThePermission(string tenant, string role)
    {
        (await HandleAsync(User(tenant, role))).Should().BeTrue(
            because: "the Admin/SystemAdmin shortcut every permission gate applies is kept, on any tenant type");
    }

    [Theory]
    [InlineData(HostTenantId)]
    [InlineData(PartnerTenantId)]
    [InlineData(CustomerTenantId)]
    public async Task HandleAsync_ShouldSucceed_WhenNonAdminRoleHoldsTheResolvedPermission(string tenant)
    {
        _roles.GetEffectivePermissionsAsync(new TenantId(tenant), EntityId.From("user-1"), Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.Ordinal) { Permission });

        (await HandleAsync(User(tenant, "Supervisor"))).Should().BeTrue();
    }

    [Theory]
    [InlineData(HostTenantId)]
    [InlineData(PartnerTenantId)]
    [InlineData(CustomerTenantId)]
    public async Task HandleAsync_ShouldNotSucceed_WhenNonAdminRoleLacksTheResolvedPermission(string tenant)
    {
        _roles.GetEffectivePermissionsAsync(Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.Ordinal) { "system:audit:export" });

        (await HandleAsync(User(tenant, "Supervisor"))).Should().BeFalse();
    }

    [Fact]
    public async Task HandleAsync_ShouldNotSucceed_WhenNonAdminPrincipalCarriesNoTenant()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("user_id", "user-1"), new Claim(ClaimTypes.Role, "Supervisor"), new Claim("permissions", Permission)],
            "Bearer"));

        (await HandleAsync(principal)).Should().BeFalse(because: "no tenant to resolve the permission in: fail closed");
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private async Task<bool> HandleAsync(ClaimsPrincipal principal)
    {
        var context = new AuthorizationHandlerContext([new TenantPermissionRequirement(Permission)], principal, resource: null);
        await _sut.HandleAsync(context);
        return context.HasSucceeded;
    }

    private static Tenant Tenant(string id, TenantType type) => new()
    {
        TenantId = id,
        Name = id,
        Status = TenantStatus.Active,
        Type = type,
        ParentTenantId = type == TenantType.Platform ? null : HostTenantId,
    };

    private static ClaimsPrincipal ManagementKey(params string[] scopes)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "key-1"),
            new("tenant_id", HostTenantId),
            new(ClaimTypes.Role, "Admin"),
            new("key_type", "management"),
        };
        claims.AddRange(scopes.Select(s => new Claim("scope", s)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
    }

    private static ClaimsPrincipal Impersonation(string? impersonatorTenant, bool readOnly, params string[] permissions)
    {
        var claims = new List<Claim>
        {
            new("sub", "operator"),
            new("tid", CustomerTenantId),
            new("role", "Admin"),
            new("impersonation", "true"),
            new("impersonator_id", "operator"),
        };
        if (impersonatorTenant is not null)
            claims.Add(new Claim("impersonator_tenant", impersonatorTenant));
        if (readOnly)
            claims.Add(new Claim("readonly", "true"));
        claims.AddRange(permissions.Select(p => new Claim("permissions", p)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "JWT"));
    }

    private static ClaimsPrincipal User(string tenant, string role) => new(new ClaimsIdentity(
        [
            new Claim("tid", tenant),
            new Claim("user_id", "user-1"),
            new Claim(ClaimTypes.Role, role),
        ],
        "Bearer"));
}
