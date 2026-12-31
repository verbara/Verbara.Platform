using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Core;
using Verbara.Platform.Core.Impersonation;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Sdk.Pro.MultiTenant;
using Hierarchy = Verbara.Platform.Api.Tests.ImpersonationPrivilegeEscalationTests.HierarchyImpersonationFactory;

namespace Verbara.Platform.Api.Tests.Auth;

/// <summary>
/// An impersonation starts on every served tenant (<c>Active</c>, <c>Warning</c>, <c>Degraded</c>) and on no other,
/// through <c>POST /management/impersonate</c>. The hierarchy check and the audit do not depend on which served status
/// the target has.
/// </summary>
/// <remarks>
/// Every case seeds a target of its own and closes the sessions it leaves open: an actor tenant holds a limited number
/// of concurrent sessions.
/// </remarks>
public sealed class ImpersonationServedTargetTests(Hierarchy hierarchy, ImpersonationApiFactory tokens)
    : IClassFixture<Hierarchy>, IClassFixture<ImpersonationApiFactory>, IAsyncLifetime
{
    private const string NotActive = """{"error":"Target tenant is not active."}""";

    [Theory]
    [InlineData(TenantStatus.Active)]
    [InlineData(TenantStatus.Warning)]
    [InlineData(TenantStatus.Degraded)]
    public async Task StartImpersonation_ShouldIssueATokenAndAuditBothTenants_WhenTheTargetIsServed(TenantStatus status)
    {
        var target = await SeedCustomerAsync(status, Hierarchy.PlatformTenantId);

        var (answer, body) = await StartAsync(Hierarchy.PlatformAdminKey, target);

        using var scope = new AssertionScope();
        answer.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("\"accessToken\"");
        (await OpenSessionsAsync(Hierarchy.PlatformTenantId, target)).Should().Be(1);
        AuditedStarts(target).Should().Be(1, "the start is audited on the caller's tenant");
        hierarchy.GetAuthEvents(target).Select(e => e.EventType).Should().Equal(
            [AuthEventTypes.ImpersonationTargetAccessed], "the access is audited on the target tenant");
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.PendingDeletion)]
    [InlineData(TenantStatus.Deleted)]
    public async Task StartImpersonation_ShouldAnswer400AndOpenNoSession_WhenTheTargetIsNotServed(TenantStatus status)
    {
        var target = await SeedCustomerAsync(status, Hierarchy.PlatformTenantId);

        var (answer, body) = await StartAsync(Hierarchy.PlatformAdminKey, target);

        using var scope = new AssertionScope();
        answer.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Be(NotActive);
        (await OpenSessionsAsync(Hierarchy.PlatformTenantId, target)).Should().Be(0);
        AuditedStarts(target).Should().Be(0);
        hierarchy.GetAuthEvents(target).Should().BeEmpty();
    }

    [Fact]
    public async Task StartImpersonation_ShouldIssueAToken_WhenAPartnerEntersItsOwnDegradedCustomer()
    {
        var target = await SeedCustomerAsync(TenantStatus.Degraded, Hierarchy.PartnerAlphaTenantId);

        var (answer, body) = await StartAsync(Hierarchy.PartnerAlphaKey, target);

        using var scope = new AssertionScope();
        answer.Should().Be(HttpStatusCode.OK, body);
        (await OpenSessionsAsync(Hierarchy.PartnerAlphaTenantId, target)).Should().Be(1);
    }

    [Fact]
    public async Task StartImpersonation_ShouldAnswer403AuditItAndOpenNoSession_WhenTheTargetIsAnotherPartnersCustomerAtWarning()
    {
        var otherPartner = await SeedAsync(TenantType.Partner, TenantStatus.Active, Hierarchy.PlatformTenantId);
        var target = await SeedCustomerAsync(TenantStatus.Warning, otherPartner);

        var (answer, body) = await StartAsync(Hierarchy.PartnerAlphaKey, target);

        using var scope = new AssertionScope();
        answer.Should().Be(HttpStatusCode.Forbidden, body);
        hierarchy.GetAuthEvents(Hierarchy.PartnerAlphaTenantId)
            .Count(e => e.EventType == AuthEventTypes.ImpersonationPrivilegeEscalationAttempted
                && Detail(e, "target_tenant_id") == target)
            .Should().Be(1, "the attempt is audited on the caller's tenant");
        (await OpenSessionsAsync(Hierarchy.PartnerAlphaTenantId, target)).Should().Be(0);
        hierarchy.GetAuthEvents(target).Should().BeEmpty("nothing was accessed");
    }

    [Fact]
    public async Task Contacts_ShouldAnswer200WithThePaymentWarning_WhenTheTokenIsForADegradedTenant()
    {
        var actor = await tokens.NewPartnerActorAsync(impersonationTimeoutMinutes: 30);
        await tokens.Services.GetRequiredService<ITenantStore>()
            .UpdateStatusAsync(actor.CustomerTenantId, TenantStatus.Degraded);
        var session = await tokens.StartImpersonationAsync(actor.Admin, actor.CustomerTenantId);

        using var client = tokens.CreateBearerClient(session.AccessToken);
        using var response = await client.GetAsync("/api/v1/contacts");
        await tokens.CloseSessionsAsync([session.SessionId]);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.TryGetValues("X-Tenant-Warning", out var warning).Should().BeTrue();
        warning.Should().Equal("payment_overdue");
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.PendingDeletion)]
    public async Task DeletePartner_ShouldSucceed_WhenItsUnservedCustomerIsActivatedToDeleteItsAgents(TenantStatus status)
    {
        var actor = await tokens.NewPartnerActorAsync(impersonationTimeoutMinutes: 30);
        var (partner, customer) = (actor.Admin.TenantId.Value, actor.CustomerTenantId);
        var agent = EntityId.New();
        await tokens.Services.GetRequiredService<IAgentStore>().SaveAsync(
            new Agent
            {
                AgentId = agent,
                TenantId = new TenantId(customer),
                UserId = EntityId.New(),
                DisplayName = "Owned",
                State = AgentState.Offline,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);
        var session = await tokens.StartImpersonationAsync(actor.Admin, customer);
        await tokens.Services.GetRequiredService<ITenantStore>().UpdateStatusAsync(customer, status);
        using var host = tokens.CreateBearerClient(tokens.PlatformAdminToken());
        using var inside = tokens.CreateBearerClient(session.AccessToken);

        // What the operator meets while the customer is not served
        (await DeleteAsync(host, $"management/tenants/{partner}")).Should().Be(HttpStatusCode.BadRequest);
        (await DeleteAsync(host, $"management/tenants/{customer}")).Should().Be(HttpStatusCode.Conflict);
        (await DeleteAsync(inside, $"admin/agents/{agent}")).Should().Be(HttpStatusCode.Forbidden);
        await tokens.CloseSessionsAsync([session.SessionId]);

        using var activated = await host.PostAsync($"/api/v1/management/tenants/{customer}/activate", content: null);
        activated.StatusCode.Should().Be(HttpStatusCode.OK);
        var entered = await tokens.StartImpersonationAsync(actor.Admin, customer);
        using var enteredClient = tokens.CreateBearerClient(entered.AccessToken);
        (await DeleteAsync(enteredClient, $"admin/agents/{agent}")).Should().Be(HttpStatusCode.NoContent);
        await tokens.CloseSessionsAsync([entered.SessionId]);

        (await DeleteAsync(host, $"management/tenants/{customer}")).Should().Be(HttpStatusCode.NoContent);
        (await DeleteAsync(host, $"management/tenants/{partner}")).Should().Be(HttpStatusCode.NoContent);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var session in await Sessions.GetActiveAsync(CancellationToken.None))
        {
            await Sessions.RevokeAsync(
                session.Id, ImpersonationSessionStatus.ManuallyRevoked, "test_cleanup", DateTimeOffset.UtcNow,
                CancellationToken.None);
        }
    }

    private IImpersonationSessionStore Sessions => hierarchy.Services.GetRequiredService<IImpersonationSessionStore>();

    private Task<string> SeedCustomerAsync(TenantStatus status, string parent) => SeedAsync(TenantType.Customer, status, parent);

    private async Task<string> SeedAsync(TenantType type, TenantStatus status, string parent)
    {
        var id = $"target-{Guid.NewGuid():N}";
        await hierarchy.Services.GetRequiredService<ITenantStore>().UpsertAsync(
            new Tenant { TenantId = id, Name = id, Status = status, Type = type, ParentTenantId = parent });
        return id;
    }

    private async Task<(HttpStatusCode Status, string Body)> StartAsync(string key, string target)
    {
        using var client = hierarchy.CreateClientFor(key);
        using var response = await client.PostAsJsonAsync(
            "/api/v1/management/impersonate", new { targetTenantId = target, readOnly = false });
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpStatusCode> DeleteAsync(HttpClient client, string route)
    {
        using var response = await client.DeleteAsync($"/api/v1/{route}");
        return response.StatusCode;
    }

    private async Task<int> OpenSessionsAsync(string actorTenant, string target) =>
        (await Sessions.GetActiveAsync(CancellationToken.None))
            .Count(s => s.ActorTenantId == actorTenant && s.TargetTenantId == target);

    private int AuditedStarts(string target) =>
        hierarchy.GetAuthEvents(Hierarchy.PlatformTenantId)
            .Count(e => e.EventType == AuthEventTypes.ImpersonationStarted && Detail(e, "targetTenantId") == target);

    private static string? Detail(AuthEvent entry, string name) =>
        entry.Details is { } details
        && details.RootElement.ValueKind == JsonValueKind.Object
        && details.RootElement.TryGetProperty(name, out var value)
            ? value.GetString()
            : null;
}
