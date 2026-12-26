using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Audit;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.8, the normal-hangup regression (design D10; spec "An ordinary voice
/// wrap-up still defers a pause"). The real <see cref="VoiceConversationBridge"/> ends an answered call whose agent leg
/// ended cleanly (no hangup evidence, so <c>agentLegAbnormal = false</c>) with the agent alive and online: the original
/// is in <c>WrapUp</c> with <c>pendingCallbackEval</c> for the grace, and the rescue worker then clears it as unworthy.
/// One fake clock drives the host (the pause endpoint <c>PUT /agents/me/state</c> and <c>GET /agents/me</c>), the
/// bridge's store, the <see cref="CallbackRescueWorker"/> and the <see cref="PendingPauseDrainWorker"/>, both workers every
/// 5 s. Throughout the wrap-up the agent's pause is deferred, as on <c>origin/main</c>; it applies only once the agent's
/// own close (<c>POST /conversations/{id}/close</c>; typification alone ends no voice wrap-up, spec audit round 3, F3)
/// ends the wrap-up. Green on <c>origin/main</c> and red on a store that counts no <c>pendingCallbackEval</c> row as
/// active work (the round-2 draft): tasks.md 2.8.
/// </summary>
public sealed class NormalHangupPauseRegressionTests
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions s_json = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task UpdateAgentState_ShouldKeepAPauseAskedDuringTheCallPendingUntilTheAgentClosesTheWrapUp_WhenTheAgentLegEndedCleanly()
    {
        await using var call = await AnsweredCall.StartAsync();
        var asked = await call.AskPauseAsync();
        asked.PendingState.Should().Be("Break", "the agent is on the call");

        await call.EndCleanlyAsync();
        var parked = call.Original();
        parked.State.Should().Be(ConversationState.WrapUp);
        parked.Metadata.Should().Contain("pendingCallbackEval", "true").And.Contain("agentLegAbnormal", "false");

        await call.TickAsync(TimeSpan.FromSeconds(10));   // drop + 10 s: inside the grace
        var inGrace = await call.MeAsync();
        inGrace.PendingState.Should().Be("Break", "the wrap-up under evaluation is still the agent's work");
        inGrace.State.Should().NotBe("Break");
        inGrace.ActiveWorkCount.Should().Be(1);

        await call.TickAsync(TimeSpan.FromSeconds(30));   // drop + 40 s: the worker cleared the marker at the grace
        call.Original().Metadata.Should().NotContainKey("pendingCallbackEval", "a clean drop of a present agent is not worth a rescue");
        var afterClear = await call.MeAsync();
        afterClear.PendingState.Should().Be("Break", "the ordinary wrap-up keeps deferring the pause");
        afterClear.State.Should().NotBe("Break");
        afterClear.ActiveWorkCount.Should().Be(1);

        var close = await call.CloseAsync();
        close.StatusCode.Should().Be(HttpStatusCode.OK, await close.Content.ReadAsStringAsync());
        await call.TickAsync(SweepInterval);

        var applied = await call.MeAsync();
        applied.State.Should().Be("Break", "the drain applies the pause once the agent's close ended the wrap-up");
        applied.PendingState.Should().BeNull();
        applied.ActiveWorkCount.Should().Be(0);
    }

    [Fact]
    public async Task UpdateAgentState_ShouldDeferAPauseAskedInTheGrace_WhenTheAgentLegEndedCleanly()
    {
        await using var call = await AnsweredCall.StartAsync();
        await call.EndCleanlyAsync();
        await call.TickAsync(TimeSpan.FromSeconds(10));   // drop + 10 s

        var asked = await call.AskPauseAsync();

        asked.PendingState.Should().Be("Break", "a pause asked during an ordinary wrap-up is deferred, not applied");
        asked.State.Should().NotBe("Break");
        asked.ActiveWorkCount.Should().Be(1);
        var inGrace = await call.MeAsync();
        inGrace.ActiveWorkCount.Should().Be(1);

        await call.TickAsync(TimeSpan.FromSeconds(30));   // drop + 40 s

        var afterClear = await call.MeAsync();
        afterClear.PendingState.Should().Be("Break");
        afterClear.State.Should().NotBe("Break");
        afterClear.ActiveWorkCount.Should().Be(1);
    }

    /// <summary>The fields of <c>GET /agents/me</c> (and of the state endpoint's answer) the regression reads.</summary>
    private sealed record AgentMe(string State, string? PendingState, int ActiveWorkCount);

    /// <summary>The host with its <see cref="TimeProvider"/> replaced by the test's fake clock.</summary>
    private sealed class ClockedHost(FakeTimeProvider time) : ConversationOwnershipApiFactory
    {
        protected override void ConfigureTestServices(IServiceCollection services)
        {
            base.ConfigureTestServices(services);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(time);
        }
    }

    /// <summary>One answered inbound call of an agent, as the bridge tracks it, with the workers on one fake clock.</summary>
    private sealed class AnsweredCall : IAsyncDisposable
    {
        private const string LinkedId = "1797733707.42";
        private const string SessionId = "s-normal-hangup";

        private readonly ClockedHost _host;
        private readonly HttpClient _client;
        private readonly VoiceConversationBridge _bridge;
        private readonly IRescueSweep _rescue;
        private readonly PendingPauseDrainWorker _drain;
        private readonly PlatformEventBus _bridgeEvents = new();
        private readonly EntityId _originalId;
        private TimeSpan _sinceSweep = TimeSpan.Zero;

        private AnsweredCall(FakeTimeProvider time)
        {
            Time = time;
            _host = new ClockedHost(time);
            var (user, agent) = _host.NewAgent("normal-hangup");
            _client = _host.ClientFor(user);
            var agents = _host.Services.GetRequiredService<IAgentStore>();
            agent.State = AgentState.Busy;   // the connect made the agent Busy
            agents.SaveAsync(agent, CancellationToken.None).GetAwaiter().GetResult();

            var original = _host.SeedConversation(
                ConversationOwner.ForAgent(agent.AgentId), ConversationState.Active, channel: ChannelType.Voice);
            original.VoiceLinkedId = LinkedId;
            original.UpdatedAt = time.GetUtcNow();
            Store.SaveAsync(original, CancellationToken.None).GetAwaiter().GetResult();
            _originalId = original.ConversationId;

            var session = new CallSession(SessionId, LinkedId, "primary", CallDirection.Inbound)
            {
                TenantId = ConversationOwnershipApiFactory.Tenant.Value,
            };
            var sessions = Substitute.For<ICallSessionManager>();
            sessions.GetById(SessionId).Returns(session);
            var voiceLeader = Substitute.For<IClusterLeader>();
            voiceLeader.IsLeader.Returns(true);
            voiceLeader.Resource.Returns(VoiceLeaderResources.AmiOwner);
            _bridge = new VoiceConversationBridge(
                sessions, new VerbaraServerPool(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance), Store,
                Substitute.For<IContactIdentityResolver>(), Substitute.For<IContactStore>(), agents,
                _host.Services.GetRequiredService<IQueueStore>(), Substitute.For<IAgentCapacityService>(), _bridgeEvents,
                voiceLeader, new FakeClock(time), NullLogger<VoiceConversationBridge>.Instance, time);

            // The agent is alive (its heartbeat) and online, so a clean drop is not worth a rescue.
            var liveness = new InMemoryAgentLivenessStore(time);
            liveness.TouchAsync(ConversationOwnershipApiFactory.Tenant, agent.AgentId, TimeSpan.FromHours(1), "node-1", CancellationToken.None)
                .GetAwaiter().GetResult();
            _rescue = NormalHangupRescueSweep.Create(Store, ConversationOwnershipApiFactory.Tenant, liveness, agents, time);

            var drainLeader = Substitute.For<IClusterLeader>();
            drainLeader.IsLeader.Returns(true);
            _drain = new PendingPauseDrainWorker(
                agents, Store, new InMemoryTenantAuthConfigStore(), new PlatformEventBus(), Substitute.For<IAuditService>(),
                drainLeader, NullLogger<PendingPauseDrainWorker>.Instance, time);
        }

        public FakeTimeProvider Time { get; }

        private IConversationStore Store => _host.Services.GetRequiredService<IConversationStore>();

        public static Task<AnsweredCall> StartAsync()
        {
            // Whole seconds of the real time, so the host's tokens are valid on the fake clock.
            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return Task.FromResult(new AnsweredCall(new FakeTimeProvider(now)));
        }

        public Conversation Original() => _host.Load(_originalId)!;

        /// <summary>The call ends with no hangup evidence on the agent leg (a clean end, <c>agentLegAbnormal = false</c>).</summary>
        public Task EndCleanlyAsync() =>
            _bridge.HandleEventAsync(new CallEndedEvent(
                SessionId, "primary", Time.GetUtcNow(), null, TimeSpan.FromSeconds(42), TimeSpan.FromSeconds(39)));

        public async Task<AgentMe> AskPauseAsync()
        {
            var response = await _client.PutAsync("/api/v1/agents/me/state", JsonContent.Create(new Dictionary<string, string> { ["state"] = "Break" }));
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<AgentMe>(s_json))!;
        }

        public async Task<AgentMe> MeAsync()
        {
            var response = await _client.GetAsync("/api/v1/agents/me");
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<AgentMe>(s_json))!;
        }

        public Task<HttpResponseMessage> CloseAsync() =>
            _client.PostAsync(ConversationOwnershipEndpointTests.Route(Original(), "close"), content: null);

        /// <summary>Moves the fake clock one second at a time; every 5 s the rescue worker and the drain worker sweep.</summary>
        public async Task TickAsync(TimeSpan duration)
        {
            for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += TimeSpan.FromSeconds(1))
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                _sinceSweep += TimeSpan.FromSeconds(1);
                if (_sinceSweep < SweepInterval)
                    continue;
                _sinceSweep = TimeSpan.Zero;
                await _rescue.SweepOnceAsync();
                await _drain.SweepOnceAsync(CancellationToken.None);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _rescue.Dispose();
            _drain.Dispose();
            _bridgeEvents.Dispose();
            _client.Dispose();
            await _host.DisposeAsync();
        }
    }

    private sealed class FakeClock(TimeProvider time) : IClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
