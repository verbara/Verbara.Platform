using System.Security.Claims;
using Verbara.Platform.Api.Auth;
using Verbara.Platform.Api.Middleware;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Pro.MultiTenant;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Verbara.Platform.Api.Tests.Auth;

/// <summary>
/// Each access check that reads <see cref="TenantServing"/>, over the six tenant statuses and on the real in-memory
/// tenant store (tenants-with-a-payment-warning-are-served, design D1): it lets the caller through exactly when the
/// caller's tenant is served.
/// </summary>
public sealed class ServedTenantAccessCheckTests
{
    private const string HostId = "platform";
    private const string PartnerId = "partner-zeta";
    private const string CustomerId = "acme";

    [Theory]
    [MemberData(nameof(TenantStatusCases.All), MemberType = typeof(TenantStatusCases))]
    public async Task TenantBoundary_ShouldLetAPartnerReachItsCustomerOnlyWhenThePartnerIsServed_WhenItIsAtAStatus(
        TenantStatus status, bool served)
    {
        using var services = new ServiceCollection()
            .AddSingleton<ITenantStore>(await StoreAsync(status))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, User = PartnerAdmin() };
        context.Items["TenantId"] = new TenantId(CustomerId);
        var nextCalled = false;
        var middleware = new TenantBoundaryValidationMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        nextCalled.Should().Be(served);
        context.Response.StatusCode.Should().Be(served ? StatusCodes.Status200OK : StatusCodes.Status403Forbidden);
    }

    [Theory]
    [MemberData(nameof(TenantStatusCases.All), MemberType = typeof(TenantStatusCases))]
    public async Task PartnerAdminGate_ShouldSucceedOnlyWhenThePartnerIsServed_WhenItIsAtAStatus(
        TenantStatus status, bool served)
    {
        var handler = new PartnerAdminAuthorizationHandler(await StoreAsync(status), Resolver());
        var context = new AuthorizationHandlerContext([new PartnerAdminRequirement()], PartnerAdmin(), resource: null);

        await handler.HandleAsync(context);

        context.HasSucceeded.Should().Be(served);
    }

    [Theory]
    [MemberData(nameof(TenantStatusCases.All), MemberType = typeof(TenantStatusCases))]
    public async Task DelegatedPlatformAdminGate_ShouldSucceedOnlyWhenThePartnerIsServed_WhenItIsAtAStatus(
        TenantStatus status, bool served)
    {
        var handler = new PlatformAdminAuthorizationHandler(await StoreAsync(status), Resolver());
        var context = new AuthorizationHandlerContext(
            [new PlatformAdminRequirement(allowPartnerDelegation: true)], PartnerAdmin(), resource: null);

        await handler.HandleAsync(context);

        context.HasSucceeded.Should().Be(served);
    }

    [Theory]
    [MemberData(nameof(TenantStatusCases.All), MemberType = typeof(TenantStatusCases))]
    public async Task SignInGate_ShouldNameTheStatusOnlyWhenTheTenantIsNotServed_WhenItIsAtAStatus(
        TenantStatus status, bool served)
    {
        var refused = await TenantServingGate.RefusedStatusAsync(
            await StoreAsync(status), PartnerId, CancellationToken.None);

        refused.Should().Be(served ? null : status);
    }

    /// <summary>The host, a Partner at <paramref name="partnerStatus"/> and that Partner's Customer.</summary>
    private static async Task<InMemoryTenantStore> StoreAsync(TenantStatus partnerStatus)
    {
        var store = new InMemoryTenantStore();
        await store.UpsertAsync(NewTenant(HostId, TenantType.Platform, TenantStatus.Active, parent: null));
        await store.UpsertAsync(NewTenant(PartnerId, TenantType.Partner, partnerStatus, HostId));
        await store.UpsertAsync(NewTenant(CustomerId, TenantType.Customer, TenantStatus.Active, PartnerId));
        return store;
    }

    private static Tenant NewTenant(string id, TenantType type, TenantStatus status, string? parent) => new()
    {
        TenantId = id,
        Name = id,
        Type = type,
        Status = status,
        ParentTenantId = parent,
    };

    private static PermissionResolver Resolver() => new(Substitute.For<IUserRoleStore>());

    private static ClaimsPrincipal PartnerAdmin() => new(new ClaimsIdentity(
        [
            new Claim("tid", PartnerId),
            new Claim("user_id", "partner-admin"),
            new Claim(ClaimTypes.Role, "Admin"),
        ],
        "Bearer"));
}
