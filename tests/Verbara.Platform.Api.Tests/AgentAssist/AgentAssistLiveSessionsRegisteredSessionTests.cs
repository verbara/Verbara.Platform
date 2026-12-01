#pragma warning disable CA2012 // Use ValueTasks correctly: NSubstitute setup chains .Returns() on ValueTask

using System.Collections.Concurrent;
using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using FluentAssertions.Execution;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Services.AgentAssist;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Audio;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.AgentAssist.DependencyInjection;
using Verbara.Sdk.Pro.AgentAssist.Engine;
using Verbara.Sdk.Pro.Licensing;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using Verbara.Sdk.VoiceAi;
using Verbara.Sdk.VoiceAi.AudioSocket;

namespace Verbara.Platform.Api.Tests.AgentAssist;

/// <summary>
/// agent-assist-sessions-stay-in-their-tenant, audit F1 (design D2): the production projection
/// <see cref="AgentAssistLiveSessions.Snapshot"/> over a session the real Pro engine registered. Pro's
/// <c>AgentAssistSession</c> constructor and <c>AgentAssistSupervisor.Add</c> are internal, so the session is made the
/// way production makes it: Pro's public <c>AddProAgentAssist</c> runs the engine as a hosted service, a
/// <see cref="CallConnectedEvent"/> starts it, a substituted ARI client answers the snoop requests and, when the engine
/// continues a snoop into the dialplan, a real <see cref="AudioSocketClient"/> connects with the id the engine set on it
/// as <c>AUDIOSOCKET_UUID</c>, standing in for Asterisk's snoop audio. No reflection: every value is read through
/// public members.
/// <list type="bullet">
/// <item>Conflict: a session whose start-time snapshot is tenant A, on a call re-stamped to tenant B, is owned by
/// nobody. Fails if the projection drops <c>s.TenantId</c> (the owner becomes B).</item>
/// <item>Late stamp: a session whose snapshot is empty, on a call stamped afterwards, is owned by the call's tenant.
/// Fails if the projection drops <c>s.CallSession</c> (the owner becomes nobody).</item>
/// </list>
/// </summary>
public sealed class AgentAssistLiveSessionsRegisteredSessionTests
{
    private const string Acme = "acme";
    private const string Globex = "globex";
    private const string ServerId = "server-1";
    private const string AudioSocketUuidVariable = "AUDIOSOCKET_UUID";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    // sdk-2-11-0-pin-cascade L10 (task 4.5): app_queue admits a queue call with the member's interface and a null agent id.
    private const string AdmittedInterface = "PJSIP/acme-agent-a1";
    private const string AdmittedAgent = "a1";
    private const string LaterInterface = "PJSIP/acme-agent-a2";
    private const string OtherTenantsInterface = "PJSIP/globex-agent-a1";

    [Fact]
    public async Task Snapshot_ShouldOwnNothing_WhenARegisteredSessionsSnapshotTenantDiffersFromItsRestampedCall()
    {
        var call = new CallSession("aa-reg-conflict", "1712345678.20", ServerId, CallDirection.Outbound) { TenantId = Acme };
        await using var engine = await RegisteredEngine.StartAsync(call);

        call.TenantId = Globex;   // re-stamped after the session took its snapshot

        var session = engine.Supervisor.ActiveSessions[call.SessionId];
        session.TenantId.Should().Be(Acme, "precondition: the engine recorded the call's tenant at start");
        session.CallSession!.TenantId.Should().Be(Globex, "precondition: the call now carries another tenant");

        var live = new AgentAssistLiveSessions(engine.Supervisor).Snapshot();

        live.Should().ContainSingle().Which.Should().Be(new LiveAssistSession(call.SessionId, null, call, ConnectedAgentInterface: null, ConnectedAgentId: "agent-1"),
            "a session whose call and recorded tenant disagree is owned by no tenant");
    }

    [Fact]
    public async Task Snapshot_ShouldOwnTheCallTenant_WhenARegisteredSessionsSnapshotIsEmptyAndTheCallIsStampedLater()
    {
        var call = new CallSession("aa-reg-late", "1712345678.21", ServerId, CallDirection.Inbound);
        await using var engine = await RegisteredEngine.StartAsync(call);

        call.TenantId = Acme;   // stamped after the session took its (empty) snapshot

        engine.Supervisor.ActiveSessions[call.SessionId].TenantId.Should().BeEmpty("precondition: the snapshot is empty");

        var live = new AgentAssistLiveSessions(engine.Supervisor).Snapshot();

        live.Should().ContainSingle().Which.Should().Be(new LiveAssistSession(call.SessionId, Acme, call, ConnectedAgentInterface: null, ConnectedAgentId: "agent-1"),
            "the call's late stamp is read through the registered session's call");
    }

    [Fact]
    public async Task Snapshot_ShouldCarryNoSentiment_WhenARegisteredSessionHasNoCallerReadingYet()
    {
        var call = new CallSession("aa-reg-sentiment", "1712345678.22", ServerId, CallDirection.Inbound) { TenantId = Acme };
        await using var engine = await RegisteredEngine.StartAsync(call);

        engine.Supervisor.ActiveSessions[call.SessionId].Context.LatestCallerSentiment.Should().BeNull("precondition: no reading yet");

        var live = new AgentAssistLiveSessions(engine.Supervisor).Snapshot();

        live.Should().ContainSingle().Which.Sentiment.Should().BeNull("the list's sentiment is null before the first reading");
    }

    // ═══ sdk-2-11-0-pin-cascade L10 (task 4.5 steps 2 and 3): the host names the agent Pro admitted ═══

    /// <summary>
    /// A queue call whose member is <see cref="AdmittedInterface"/> when Pro admits the session (interface only, as
    /// app_queue's report announces it), then loses that member: the live call names no member and no agent id.
    /// </summary>
    private static async Task<(CallSession Call, RegisteredEngine Engine)> AdmitThenLoseMemberAsync(string sessionId, string linkedId)
    {
        var call = new CallSession(sessionId, linkedId, ServerId, CallDirection.Inbound) { TenantId = Acme, AgentInterface = AdmittedInterface };
        var engine = await RegisteredEngine.StartAsync(call, agentInterface: AdmittedInterface, agentId: null);
        call.AgentInterface = null;   // the call lost its member after admission
        call.AgentId = null;
        return (call, engine);
    }

    private static InProcessAgentAssistLiveSessionStore InProcessStore(RegisteredEngine engine) =>
        new InProcessAgentAssistLiveSessionStore(new AgentAssistLiveSessions(engine.Supervisor));

    [Fact]
    public async Task InProcessListAsync_ShouldNameTheAdmittedAgent_WhenTheCallLostItsMemberAfterAdmission()
    {
        var (call, engine) = await AdmitThenLoseMemberAsync("aa-reg-lost-list", "1712345678.23");
        await using var _ = engine;

        var records = await InProcessStore(engine).ListAsync(Acme, CancellationToken.None);

        records.Should().ContainSingle("precondition: the session is owned by acme").Which.AgentId.Should().Be(AdmittedAgent,
            "the Monitor names the agent of the connection that admitted the session, not the live call's member");
        call.AgentInterface.Should().BeNull("precondition: the live call names no member");
    }

    [Fact]
    public async Task InProcessFindAsync_ShouldNameTheAdmittedAgent_WhenTheCallLostItsMemberAfterAdmission()
    {
        var (call, engine) = await AdmitThenLoseMemberAsync("aa-reg-lost-find", "1712345678.24");
        await using var _ = engine;

        var record = await InProcessStore(engine).FindAsync(Acme, call.SessionId, CancellationToken.None);

        record.Should().NotBeNull("precondition: acme finds its own session");
        record!.AgentId.Should().Be(AdmittedAgent, "the whisper target is the agent the session was admitted with");
    }

    [Fact]
    public async Task AssistSessionFeedOf_ShouldCarryTheAdmittedIdentity_WhenTheCallLostItsMemberAfterAdmission()
    {
        // The Sdk's one connect that publishes an agent id (OnAgentConnected) publishes it with the frame's interface.
        var call = new CallSession("aa-reg-lost-feed", "1712345678.25", ServerId, CallDirection.Inbound) { TenantId = Acme, AgentInterface = AdmittedInterface, AgentId = AdmittedAgent };
        await using var engine = await RegisteredEngine.StartAsync(call, agentInterface: AdmittedInterface, agentId: AdmittedAgent);
        call.AgentInterface = null;   // the call lost its member after admission
        call.AgentId = null;

        var feed = AgentAssistBridge.AssistSessionFeed.Of(engine.Supervisor.ActiveSessions[call.SessionId]);

        (feed.ConnectedAgentInterface, feed.ConnectedAgentId).Should().Be((AdmittedInterface, AdmittedAgent),
            "the bridge's feed carries both values of the connection that admitted the session");
    }

    /// <summary>Step 3: a member that joins the kept session later (Pro keeps it) does not rename it.</summary>
    [Fact]
    public async Task InProcessListAndFindAsync_ShouldNameTheAdmittedAgent_WhenALaterMemberIsOnTheCall()
    {
        var call = new CallSession("aa-reg-later", "1712345678.26", ServerId, CallDirection.Inbound) { TenantId = Acme, AgentInterface = AdmittedInterface };
        await using var engine = await RegisteredEngine.StartAsync(call, agentInterface: AdmittedInterface, agentId: null);
        call.AgentInterface = LaterInterface;   // a later member of the same call

        var store = InProcessStore(engine);
        var listed = await store.ListAsync(Acme, CancellationToken.None);
        var found = await store.FindAsync(Acme, call.SessionId, CancellationToken.None);

        using (new AssertionScope())
        {
            listed.Should().ContainSingle("precondition: the session is owned by acme").Which.AgentId.Should().Be(AdmittedAgent,
                "the list names the admitted agent, not the later member");
            found.Should().NotBeNull("precondition: acme finds its own session");
            found?.AgentId.Should().Be(AdmittedAgent, "the whisper target is the admitted agent, not the later member");
        }
    }

    /// <summary>Step 3: a captured interface of another tenant names no agent of the owner tenant.</summary>
    [Fact]
    public async Task InProcessListAndFindAsync_ShouldNameNoAgent_WhenTheCapturedInterfaceIsOfAnotherTenant()
    {
        var call = new CallSession("aa-reg-foreign", "1712345678.27", ServerId, CallDirection.Inbound) { TenantId = Acme, AgentInterface = OtherTenantsInterface };
        await using var engine = await RegisteredEngine.StartAsync(call, agentInterface: OtherTenantsInterface, agentId: null);
        call.AgentInterface = LaterInterface;   // the live call now names an acme agent

        var store = InProcessStore(engine);
        var listed = await store.ListAsync(Acme, CancellationToken.None);
        var found = await store.FindAsync(Acme, call.SessionId, CancellationToken.None);

        using (new AssertionScope())
        {
            listed.Should().ContainSingle("precondition: the session is owned by acme").Which.AgentId.Should().BeNull(
                "a globex interface names no acme agent, and the captured id is null");
            found.Should().NotBeNull("precondition: acme finds its own session");
            found?.AgentId.Should().BeNull("a globex interface names no acme agent, and the captured id is null");
        }
    }

    /// <summary>The Pro engine running in a bare container, with one session registered for a given call.</summary>
    private sealed class RegisteredEngine : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IReadOnlyList<IHostedService> _hosted;
        private readonly ConcurrentBag<AudioSocketClient> _clients;
        private readonly SubscribedSignal _events;

        private RegisteredEngine(
            ServiceProvider provider, IReadOnlyList<IHostedService> hosted, ConcurrentBag<AudioSocketClient> clients,
            SubscribedSignal events)
        {
            _provider = provider;
            _events = events;
            _hosted = hosted;
            _clients = clients;
            Supervisor = provider.GetRequiredService<AgentAssistSupervisor>();
        }

        public AgentAssistSupervisor Supervisor { get; }

        /// <summary>
        /// Starts the engine and registers one session for <paramref name="call"/>, admitted by a
        /// <see cref="CallConnectedEvent"/> whose positional agent id is <paramref name="agentId"/> and whose
        /// <c>AgentInterface</c> is <paramref name="agentInterface"/> (by default <c>"agent-1"</c> and none).
        /// </summary>
        public static async Task<RegisteredEngine> StartAsync(CallSession call, string? agentInterface = null, string? agentId = "agent-1")
        {
            using var guard = new CancellationTokenSource(Bound);
            var events = new SubscribedSignal();
            var sessions = Substitute.For<ICallSessionManager>();
            sessions.Events.Returns(events);
            sessions.GetById(call.SessionId).Returns(call);

            var audio = new AudioSocketServer(new AudioSocketOptions { Port = 0 }, NullLogger<AudioSocketServer>.Instance);
            var clients = new ConcurrentBag<AudioSocketClient>();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMetrics();
            services.AddSingleton(sessions);
            services.AddSingleton(PoolWithAri(audio, clients));
            services.AddSingleton(audio);                                  // the engine's TryAdd keeps this one
            services.AddSingleton<ILicenseGuard>(new AllowEverything());   // AddProLicenseGuard's TryAdd keeps this one
            services.AddTransient<SpeechRecognizer, SilentRecognizer>();
            // Without an advertised address the engine creates no snoop; the fake dialplan below ignores its value.
            services.AddProAgentAssist(b => b.WithSnoop(o => o.AudioSocketAdvertisedAddress = "127.0.0.1:9093"));

            var provider = services.BuildServiceProvider();
            var hosted = provider.GetServices<IHostedService>().ToList();
            foreach (var service in hosted)
                await service.StartAsync(guard.Token);

            // The engine subscribes after its AudioSocket server is listening.
            await events.Subscribed.WaitAsync(guard.Token);

            var engine = new RegisteredEngine(provider, hosted, clients, events);
            var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (engine.Supervisor.SessionStarted.Subscribe(s =>
                   {
                       if (s.SessionId == call.SessionId)
                           registered.TrySetResult();
                   }))
            {
                events.OnNext(new CallConnectedEvent(call.SessionId, ServerId, DateTimeOffset.UtcNow, agentId, "support", TimeSpan.Zero)
                {
                    AgentInterface = agentInterface,
                });
                await registered.Task.WaitAsync(guard.Token);
            }

            return engine;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var service in _hosted)
                await service.StopAsync(CancellationToken.None);
            foreach (var client in _clients)
                await client.DisposeAsync();
            await _provider.DisposeAsync();
            _events.Dispose();
        }

        /// <summary>
        /// A node whose ARI client answers the snoop requests and plays Asterisk's dialplan: continuing a snoop
        /// connects one AudioSocket client to <paramref name="audio"/> with the id the engine set on that snoop.
        /// </summary>
        private static VerbaraServerPool PoolWithAri(AudioSocketServer audio, ConcurrentBag<AudioSocketClient> clients)
        {
            var uuids = new ConcurrentDictionary<string, Guid>(StringComparer.Ordinal);
            var pool = new VerbaraServerPool(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);
            var ami = Substitute.For<IAmiConnection>();
            ami.State.Returns(AmiConnectionState.Connected);
            var server = new VerbaraServer(ami, NullLogger<VerbaraServer>.Instance);

            var channels = Substitute.For<IAriChannelsResource>();
            channels.SnoopAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(),
                    Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(c => ValueTask.FromResult(new AriChannel { Id = c.ArgAt<string?>(4) ?? "snoop" }));
            channels.SetVariableAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c =>
                {
                    if (c.ArgAt<string>(1) == AudioSocketUuidVariable)
                        uuids[c.ArgAt<string>(0)] = Guid.Parse(c.ArgAt<string>(2));
                    return ValueTask.CompletedTask;
                });
            channels.ContinueAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>(),
                    Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(c => new ValueTask(ConnectAsync(uuids[c.ArgAt<string>(0)], c.ArgAt<CancellationToken>(5))));
            channels.HangupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
            var ari = Substitute.For<IAriClient>();
            ari.Channels.Returns(channels);

            server.SetAriClient(ari);
            pool.AddExistingServer(ServerId, server);
            return pool;

            async Task ConnectAsync(Guid id, CancellationToken ct)
            {
                var client = new AudioSocketClient("127.0.0.1", audio.BoundPort, id);
                clients.Add(client);
                await client.ConnectAsync(ct);
            }
        }
    }

    /// <summary>The session-event stream, with a signal for the moment the engine subscribes to it.</summary>
    private sealed class SubscribedSignal : IObservable<SessionDomainEvent>, IDisposable
    {
        private readonly Subject<SessionDomainEvent> _events = new();
        private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Subscribed => _subscribed.Task;

        public IDisposable Subscribe(IObserver<SessionDomainEvent> observer)
        {
            var subscription = _events.Subscribe(observer);
            _subscribed.TrySetResult();
            return subscription;
        }

        public void OnNext(SessionDomainEvent value) => _events.OnNext(value);

        public void Dispose() => _events.Dispose();
    }

    private sealed class AllowEverything : ILicenseGuard
    {
        public ValueTask<LicenseGuardResult> CanExecuteAsync(LicenseFeature feature, CancellationToken ct) =>
            ValueTask.FromResult(CanExecute(feature));

        public LicenseGuardResult CanExecute(LicenseFeature feature) => new(Allowed: true, Reason: null);
    }

    /// <summary>A recognizer that drains the audio and recognizes nothing: a quiet call.</summary>
    private sealed class SilentRecognizer : SpeechRecognizer
    {
        public override string ProviderName => "Silent";

        public override async IAsyncEnumerable<SpeechRecognitionResult> StreamAsync(
            IAsyncEnumerable<ReadOnlyMemory<byte>> audioFrames,
            AudioFormat format,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var _ in audioFrames.WithCancellation(ct).ConfigureAwait(false))
            {
                // Each frame is read and dropped: nothing in it is recognized.
            }

            yield break;
        }
    }
}
