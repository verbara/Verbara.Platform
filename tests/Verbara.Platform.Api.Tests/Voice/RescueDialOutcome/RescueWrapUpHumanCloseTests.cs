using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reactive.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Platform.Switchboard;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.8 (design D10; spec "A human close ends the rescue", "A stuck rescue
/// stays with the supervisor"), over the real <c>Program.cs</c> pipeline:
/// <list type="bullet">
/// <item>a stuck original the former agent closes through <c>POST /conversations/{id}/close</c> while the wrap-up
/// timeout pass runs is closed once, by the human: the pass, which runs as another pod over its own store, never lists
/// it, so a close that lands between the pass's read and its closes leaves it nothing to write;</item>
/// <item>an escalated original stays in the supervisor's stuck view and is re-armable 10 minutes after its escalation,
/// with the rescue worker and the wrap-up timeout sweeping all along on one fake clock; the supervisor close closes
/// it.</item>
/// </list>
/// Runs over the InMemory host and over a Postgres host (<see cref="RescueWrapUpHumanClosePostgresTests"/>). Widened
/// window (the close inside the pass) and repeat-under-load: tasks.md 2.8.
/// </summary>
public abstract class RescueWrapUpHumanCloseTestsBase
{
    private const int Rounds = 20;

    /// <summary>A host for one test, and a store of another pod over the same conversations.</summary>
    protected abstract Task<(ConversationOwnershipApiFactory Host, IConversationStore OtherPod)> CreateHostAsync();

    private static Conversation SeedStuckOriginal(ConversationOwnershipApiFactory host, Agent formerAgent)
    {
        var original = host.SeedConversation(
            ConversationOwner.ForAgent(formerAgent.AgentId),
            ConversationState.WrapUp,
            new Dictionary<string, string>
            {
                ["agentLegAbnormal"] = "true",
                ["callbackNumber"] = "+15550100",
                [CallbackRescueKeys.CallbackRescueTaken] = "true",
                [CallbackRescueKeys.CallbackAttempts] = "3",
                [CallbackRescueKeys.CallbackStuck] = "true",
            },
            ChannelType.Voice);
        // Escalated 10 minutes ago and untouched since: far past the 120 s wrap-up timeout.
        original.UpdatedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10);
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IConversationStore>().SaveAsync(original, CancellationToken.None)
            .GetAwaiter().GetResult();
        return original;
    }

    /// <summary>The wrap-up timeout pass of another pod: its own store, its own event bus, a clock an hour ahead.</summary>
    private static TimeoutPod NewTimeoutPod(ProbeConversationStore store)
    {
        var tenants = Substitute.For<ITenantStore>();
        tenants.GetAllActiveAsync(Arg.Any<CancellationToken>()).Returns(
            [new Tenant { TenantId = ConversationOwnershipApiFactory.Tenant.Value, Name = "Customer", Status = TenantStatus.Active }]);
        var now = DateTimeOffset.UtcNow + TimeSpan.FromHours(1);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(now);
        var events = new PlatformEventBus();
        var closed = new List<string>();
        var subscription = events.Events.OfType<ConversationStateChangedEvent>().Subscribe(e =>
        {
            lock (closed)
                closed.Add(e.ConversationId);
        });
        var worker = new ConversationTimeoutWorker(
            store, tenants, Substitute.For<IConversationSwitchboard>(), events, clock,
            new Verbara.Platform.Api.Health.ServiceHeartbeat(), Options.Create(new DistributionOptions()),
            NullLogger<ConversationTimeoutWorker>.Instance);
        return new TimeoutPod(worker, events, subscription, closed, now);
    }

    private static async Task<HttpResponseMessage> HumanCloseAsync(HttpClient client, Conversation original) =>
        await client.PostAsync(ConversationOwnershipEndpointTests.Route(original, "close"), content: null);

    private static void ShouldBeClosedOnceByTheHuman(
        ConversationOwnershipApiFactory host, Conversation original, TimeoutPod pod, HttpResponseMessage close, string because)
    {
        close.StatusCode.Should().Be(HttpStatusCode.OK, because);
        var stored = host.Load(original.ConversationId)!;
        stored.State.Should().Be(ConversationState.Closed, because);
        stored.ClosedAt.Should().NotBe(pod.Now, "the timeout pass never closed it ({0})", because);
        pod.Closed.Should().NotContain(original.ConversationId.Value, "the timeout pass announced no close of it ({0})", because);
    }

    [Fact]
    public async Task ProcessTimeoutsAsync_ShouldLeaveTheCloseToTheHuman_WhenTheFormerAgentClosesAStuckOriginalDuringThePass()
    {
        var (host, otherPod) = await CreateHostAsync();
        await using var _ = host;
        var (user, agent) = host.NewAgent("former");
        var original = SeedStuckOriginal(host, agent);
        using var client = host.ClientFor(user);
        var probe = new ProbeConversationStore(otherPod, detached: true);
        using var pod = NewTimeoutPod(probe);
        HttpResponseMessage? close = null;
        probe.AfterWrapUpList(async () => close ??= await HumanCloseAsync(client, original));   // the widened window

        await pod.Worker.ProcessTimeoutsAsync(CancellationToken.None);
        await pod.Worker.ProcessTimeoutsAsync(CancellationToken.None);

        close.Should().NotBeNull("the agent's close ran between the pass's read and its closes");
        ShouldBeClosedOnceByTheHuman(host, original, pod, close!, "the close inside the pass");
    }

    [Fact]
    public async Task ProcessTimeoutsAsync_ShouldLeaveTheCloseToTheHuman_WhenTheFormerAgentsCloseRacesThePass()
    {
        var (host, otherPod) = await CreateHostAsync();
        await using var _ = host;
        var (user, agent) = host.NewAgent("former");
        using var client = host.ClientFor(user);
        using var pod = NewTimeoutPod(new ProbeConversationStore(otherPod, detached: true));

        for (var round = 0; round < Rounds; round++)
        {
            var original = SeedStuckOriginal(host, agent);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pass = Task.Run(async () =>
            {
                await start.Task;
                await pod.Worker.ProcessTimeoutsAsync(CancellationToken.None);
            });
            var human = Task.Run(async () =>
            {
                await start.Task;
                return await HumanCloseAsync(client, original);
            });

            start.SetResult();
            await Task.WhenAll(pass, human);
            await pod.Worker.ProcessTimeoutsAsync(CancellationToken.None);

            ShouldBeClosedOnceByTheHuman(host, original, pod, await human, $"round {round}");
        }
    }

    [Theory]
    [InlineData("retry-callback")]
    [InlineData("close")]
    public async Task SupervisorAction_ShouldFindTheEscalatedOriginalStillStuck_WhenTenMinutesPassedSinceTheEscalation(string action)
    {
        var (host, otherPod) = await CreateHostAsync();
        await using var _ = host;
        using var rig = new RescueReplayRig(otherPod, ConversationOwnershipApiFactory.Tenant.Value, dialableTrunk: false, withTimeoutWorker: true);
        var originalId = await rig.SeedDroppedOriginalAsync();
        DateTimeOffset? escalatedAt = null;
        await rig.RunAsync(TimeSpan.FromMinutes(1), async () =>
        {
            if (escalatedAt is null && (await rig.GetAsync(originalId))!.Metadata.ContainsKey(CallbackRescueKeys.CallbackStuck))
                escalatedAt = rig.Time.GetUtcNow();
        });
        escalatedAt.Should().NotBeNull("an undialable rescue escalates within a minute of the drop");

        await rig.RunAsync(escalatedAt!.Value + TimeSpan.FromMinutes(10) - rig.Time.GetUtcNow(), async () =>
            (await rig.GetAsync(originalId))!.State.Should().Be(ConversationState.WrapUp, "an escalated original stays in WrapUp"));

        (await rig.Store.ListCallbackStuckAsync(rig.Tenant, CancellationToken.None))
            .Select(c => c.ConversationId).Should().Contain(originalId, "it stays in the supervisor's stuck view (design D10)");
        using var supervisor = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));
        var route = $"/api/v1/supervisor/conversations/{originalId.Value}/{action}";
        var response = action == "close"
            ? await supervisor.PostAsJsonAsync(route, new Dictionary<string, string> { ["reason"] = "handled by phone" })
            : await supervisor.PostAsJsonAsync(route, new Dictionary<string, string>());

        var stored = host.Load(originalId)!;
        if (action == "close")
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            stored.State.Should().Be(ConversationState.Closed, "the supervisor close ends the rescue");
            (await rig.Store.ListCallbackStuckAsync(rig.Tenant, CancellationToken.None))
                .Select(c => c.ConversationId).Should().NotContain(originalId);
            await rig.RunAsync(TimeSpan.FromMinutes(1));
            (await rig.GetAsync(originalId))!.State.Should().Be(ConversationState.Closed);
            rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle("a closed original is never escalated again");
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
            stored.State.Should().Be(ConversationState.WrapUp);
            stored.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true")
                .And.NotContainKey(CallbackRescueKeys.CallbackStuck);
        }
    }

    private sealed class TimeoutPod(
        ConversationTimeoutWorker worker, PlatformEventBus events, IDisposable subscription, List<string> closed, DateTimeOffset now)
        : IDisposable
    {
        public ConversationTimeoutWorker Worker { get; } = worker;

        public DateTimeOffset Now { get; } = now;

        public IReadOnlyList<string> Closed
        {
            get
            {
                lock (closed)
                    return [.. closed];
            }
        }

        public void Dispose()
        {
            subscription.Dispose();
            Worker.Dispose();
            events.Dispose();
        }
    }
}

/// <summary>Task 2.8's human and supervisor closes over the InMemory host; the other pod reads detached copies.</summary>
public sealed class RescueWrapUpHumanCloseInMemoryTests : RescueWrapUpHumanCloseTestsBase
{
    /// <inheritdoc />
    protected override Task<(ConversationOwnershipApiFactory Host, IConversationStore OtherPod)> CreateHostAsync()
    {
        var host = new ConversationOwnershipApiFactory();
        var store = host.Services.GetRequiredService<IConversationStore>();
        return Task.FromResult<(ConversationOwnershipApiFactory, IConversationStore)>((host, store));
    }
}

/// <summary>Task 2.8's human and supervisor closes over a Postgres host; the other pod has its own data source.</summary>
[Trait("Category", "Integration")]
public sealed class RescueWrapUpHumanClosePostgresTests : RescueWrapUpHumanCloseTestsBase, IClassFixture<RescuePostgresFixture>
{
    private readonly RescuePostgresFixture _db;

    public RescueWrapUpHumanClosePostgresTests(RescuePostgresFixture db) => _db = db;

    /// <inheritdoc />
    protected override async Task<(ConversationOwnershipApiFactory Host, IConversationStore OtherPod)> CreateHostAsync()
    {
        var database = await _db.CreateDatabaseAsync();
        return (new PostgresConversationApiFactory(_db.StoreFor(database)), _db.StoreFor(database));
    }
}
