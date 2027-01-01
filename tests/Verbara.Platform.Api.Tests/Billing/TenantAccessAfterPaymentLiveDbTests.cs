using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Licensing;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>
/// tenant-status-follows-the-worst-overdue-invoice task 2.5: who can sign in, and whether the tenant's waiting conversations
/// are offered, follow the status a payment leaves. One suspended tenant per order of payment, through the real routes, the
/// host's distribution worker and a real, migrated Postgres.
/// </summary>
[Collection(PaymentLiveDbGroup.Name)]
public sealed class TenantAccessAfterPaymentLiveDbTests(PaymentLiveDbHost host)
{
    private const string Password = "Paid-Invoice-Passw0rd!";

    [Fact]
    public async Task Login_ShouldStayRefusedUntilTheWorstInvoiceIsPaid_WhenTheLighterIsPaidFirst()
    {
        var tenant = await SeedAsync();
        await ShouldBeRefusedAsync(tenant);

        await PayAsync(tenant, tenant.Lighter);

        (await host.StatusAsync(tenant.Id)).Should().Be(TenantStatus.Suspended);
        await ShouldBeRefusedAsync(tenant);
        (await DistributeAsync(tenant)).Should().Be(ConversationState.Queued, "a suspended tenant is not served");

        await PayAsync(tenant, tenant.Worst);

        (await host.StatusAsync(tenant.Id)).Should().Be(TenantStatus.Active);
        await ShouldSignInAsync(tenant);
    }

    [Fact]
    public async Task Login_ShouldSucceedAndWaitingWorkBeOffered_WhenTheWorstInvoiceIsPaidFirst()
    {
        var tenant = await SeedAsync();
        await ShouldBeRefusedAsync(tenant);
        (await DistributeAsync(tenant)).Should().Be(ConversationState.Queued, "a suspended tenant is not served");

        await PayAsync(tenant, tenant.Worst);

        (await host.StatusAsync(tenant.Id)).Should().Be(TenantStatus.Warning);
        await ShouldSignInAsync(tenant);
        (await DistributeAsync(tenant)).Should().Be(ConversationState.Offered);
        (await ConversationAsync(tenant)).Metadata.Should().Contain("_offeredTo", tenant.Agent.Value);

        await PayAsync(tenant, tenant.Lighter);

        (await host.StatusAsync(tenant.Id)).Should().Be(TenantStatus.Active);
        await ShouldSignInAsync(tenant);
    }

    private sealed record Seeded(string Id, string Email, string Worst, string Lighter, EntityId Agent, EntityId Conversation);

    /// <summary>A suspended tenant with two overdue invoices, and an available agent of the queue a conversation waits in.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var id = await host.SeedTenantAsync(TenantStatus.Suspended);
        var tenant = new TenantId(id);
        var worst = await host.SeedOverdueAsync(id, TenantStatus.Suspended);
        var lighter = await host.SeedOverdueAsync(id, TenantStatus.Warning);
        var now = DateTimeOffset.UtcNow;

        var user = new User
        {
            UserId = EntityId.New(),
            TenantId = tenant,
            Email = $"agent@{id}.test",
            DisplayName = "Agent",
            Role = UserRole.Agent,
            Status = UserStatus.Active,
            PasswordHash = PasswordService.HashPassword(Password),
            CreatedAt = now,
        };
        await host.Get<IUserStore>().CreateAsync(user, CancellationToken.None);
        var agent = new Agent
        {
            AgentId = EntityId.New(),
            TenantId = tenant,
            UserId = user.UserId,
            DisplayName = user.DisplayName,
            State = AgentState.Available,
            CreatedAt = now,
        };
        await host.Get<ILicensedAgentChangeWriter>().CommitAgentCreatedAsync(agent, actorUserId: null, CancellationToken.None);
        var queue = new Queue { QueueId = EntityId.New(), TenantId = tenant, Name = "Support", CreatedAt = now };
        await host.Get<IQueueStore>().SaveAsync(queue, CancellationToken.None);
        await host.Get<IQueueMembershipStore>().SaveAsync(new QueueMembership
        {
            TenantId = tenant,
            QueueId = queue.QueueId,
            AgentId = agent.AgentId,
            Source = MembershipSource.Manual,
            CreatedAt = now,
        }, CancellationToken.None);

        var contact = new Contact { ContactId = EntityId.New(), TenantId = tenant, CreatedAt = now };
        contact.AddAddress(new ChannelAddress(ChannelType.WebChat, $"webchat-{id}"));
        await host.Get<IContactStore>().SaveAsync(contact, CancellationToken.None);
        var conversation = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = tenant,
            ContactId = contact.ContactId,
            Channel = ChannelType.WebChat,
            Owner = ConversationOwner.ForQueue(queue.QueueId),
            State = ConversationState.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            LastMessageAt = now,
        };
        await host.Get<IConversationStore>().SaveAsync(conversation, CancellationToken.None);
        return new Seeded(id, user.Email, worst, lighter, agent.AgentId, conversation.ConversationId);
    }

    private async Task PayAsync(Seeded tenant, string invoice)
    {
        var (status, body) = await host.PayAsync(tenant.Id, invoice);
        status.Should().Be(HttpStatusCode.OK, body);
    }

    // The test host strips its hosted services, so the worker is built over the host's own singletons.
    private async Task<ConversationState> DistributeAsync(Seeded tenant)
    {
        using var worker = ActivatorUtilities.CreateInstance<QueueDistributionWorker>(host.Services);
        await worker.DistributeAsync(CancellationToken.None);
        return (await ConversationAsync(tenant)).State;
    }

    private async Task<Conversation> ConversationAsync(Seeded tenant) =>
        (await host.Get<IConversationStore>().GetByIdAsync(new TenantId(tenant.Id), tenant.Conversation, CancellationToken.None))!;

    private async Task ShouldBeRefusedAsync(Seeded tenant)
    {
        using var response = await LoginAsync(tenant);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"tenant-suspended"}""");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task ShouldSignInAsync(Seeded tenant)
    {
        using var response = await LoginAsync(tenant);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("accessToken").GetString().Should().NotBeNullOrEmpty();
    }

    private async Task<HttpResponseMessage> LoginAsync(Seeded tenant)
    {
        using var client = host.CreateClient();
        return await client.PostAsJsonAsync(
            new Uri("/api/v1/auth/login", UriKind.Relative), new { tenantId = tenant.Id, email = tenant.Email, password = Password });
    }
}
