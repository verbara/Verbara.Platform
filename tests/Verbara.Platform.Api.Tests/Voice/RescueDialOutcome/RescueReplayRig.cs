using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Verbara.Platform.Api.Health;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.OutboundTrunk;
using Verbara.Platform.Audit;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.InMemory;
using Verbara.Platform.Switchboard;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.Dialer.Execution;
using Verbara.Sdk.Pro.MultiTenant;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using static Verbara.Platform.Api.Tests.OutboundTrunk.TrunkFakes;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.5: the production rescue path over a replayed AMI capture. The real
/// <see cref="CallbackRescueWorker"/>, <see cref="CallbackOriginator"/>, Pro's <see cref="DefaultOriginateExecutor"/> and
/// <see cref="DialableTrunkResolver"/> run against one conversation store, a <see cref="ReplayAmiConnection"/> as the
/// primary AMI server, and a fake clock; the worker sweeps every 5 s of fake time, as in production
/// (<see cref="CallbackRescueWorker.DefaultSweepInterval"/>). The tests assert only what the store, the audit trail and
/// the AMI connection show, never the rescue's internals, so the fix (tasks 1.6-2.8) changes this rig's wiring, not the
/// tests' assertions.
/// </summary>
internal sealed class RescueReplayRig : IDisposable
{
    public const string PrimaryNode = "primary";
    public const string CustomerNumber = "55518490001";
    public const string TrunkHost = "10.159.84.30";
    public static readonly TimeSpan SweepInterval = CallbackRescueWorker.DefaultSweepInterval;

    private readonly IQueueStore _queues = Substitute.For<IQueueStore>();
    private readonly ITenantStore _tenants = Substitute.For<ITenantStore>();
    private readonly ITenantStore _activeTenants = Substitute.For<ITenantStore>();
    private readonly EntityId _queueId;
    private readonly ConversationTimeoutWorker? _timeouts;

    public RescueReplayRig(
        IConversationStore? store = null, string tenant = "m1", bool dialableTrunk = true, bool withTimeoutWorker = false,
        EntityId? queueId = null, FakeTimeProvider? time = null, IAgentLivenessStore? liveness = null, IAgentStore? agents = null,
        ICallSessionManager? callSessions = null, ILogger<CallbackRescueOutcomeApplier>? applierLogger = null,
        string outboundCallerId = "+5716019990000")
    {
        // Task 2.8: a test that drives the host's endpoints too passes the host's clock, and the agent stores the
        // worthiness check reads (an agent alive and online makes a clean drop unworthy).
        Time = time ?? new FakeTimeProvider(DateTimeOffset.Parse("2026-12-21T04:00:00Z", CultureInfo.InvariantCulture));
        // Two rigs over one database are two replicas of one tenant: they share the origin queue (task 2.4).
        _queueId = queueId ?? EntityId.New();
        Tenant = new TenantId(tenant);
        Store = store ?? new InMemoryConversationStore();
        Clock = new FakeClock(Time);

        _queues.GetByIdAsync(Tenant, _queueId, Arg.Any<CancellationToken>())
            .Returns(new Queue { QueueId = _queueId, TenantId = Tenant, Name = "q1", CreatedAt = Time.GetUtcNow() });
        _queues.ListAsync(Arg.Any<TenantId>(), Arg.Any<PagedQuery>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<Queue>([], 0, 1, 500));
        _tenants.GetAsync(tenant, Arg.Any<CancellationToken>())
            .Returns(new Tenant { TenantId = tenant, Name = "M1", Options = new TenantOptions { OutboundCallerId = outboundCallerId } });
        Contacts.ResolveAsync(Arg.Any<TenantId>(), Arg.Any<ChannelAddress>(), Arg.Any<CancellationToken>())
            .Returns(new Contact { ContactId = EntityId.New(), TenantId = Tenant, CreatedAt = Time.GetUtcNow() });

        Pool = new VerbaraServerPool(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);
        Pool.AddExistingServer(PrimaryNode, new VerbaraServer(Connection, NullLogger<VerbaraServer>.Instance));

        // The lab's trunk t-1: an IP trunk with a host is dialable; credentials only (no host) is not (task 0.4).
        var trunks = new FakeTrunkStore().Add(tenant, dialableTrunk ? IpTrunk(1, "pstn-default", TrunkHost) : AuthOnlyTrunk(1, "pstn-default"));
        var executor = new DefaultOriginateExecutor(Pool, NullLogger<DefaultOriginateExecutor>.Instance, timeProvider: Time);
        Executor = executor;
        // Task 2.2: the send step registers each dial with the outcome observer before it sends. Task 2.3: the observer's
        // sink is the outcome applier, which also decides the deadline and the escalations for the worker.
        // rescue-callback-follow-ups task 1.2: with this pod's sessions given, the deadline uses the production liveness over
        // the same primary connection, instead of the settable one.
        IRescueCallLiveness calls = callSessions is null
            ? CallLiveness
            : new SessionRescueCallLiveness(callSessions, Pool, Time, NullLogger<SessionRescueCallLiveness>.Instance);
        Applier = new CallbackRescueOutcomeApplier(
            Store, AuthConfig, Audit, EventBus, calls, Options.Create(Rescue), Time,
            applierLogger ?? NullLogger<CallbackRescueOutcomeApplier>.Instance);
        Observer = new RescueDialOutcomeObserver(
            Pool, Applier, Options.Create(Rescue), Time, NullLogger<RescueDialOutcomeObserver>.Instance);
        Originator = new CallbackOriginator(
            Store, _queues, _tenants, Contacts, executor, Resolver(null, trunks, "pstn-default"), Observer, Clock,
            NullLogger<CallbackOriginator>.Instance);

        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(true);
        leader.Resource.Returns(VoiceLeaderResources.AmiOwner);
        Leader = leader;

        Worker = new CallbackRescueWorker(
            Store, Originator, Observer, Applier, AuthConfig, liveness ?? new InMemoryAgentLivenessStore(Time), agents ?? new InMemoryAgentStore(),
            new PrimaryAmiVoiceConnectionStatus(Pool, new ConfigurationBuilder().Build()), Options.Create(Rescue), leader,
            NullLogger<CallbackRescueWorker>.Instance, Time);

        if (withTimeoutWorker)
        {
            _activeTenants.GetAllActiveAsync(Arg.Any<CancellationToken>())
                .Returns([new Tenant { TenantId = tenant, Name = "M1", Status = TenantStatus.Active }]);
            _timeouts = new ConversationTimeoutWorker(
                Store, _activeTenants, Substitute.For<IConversationSwitchboard>(), EventBus, Clock,
                new Verbara.Platform.Api.Health.ServiceHeartbeat(), Options.Create(new DistributionOptions()),
                NullLogger<ConversationTimeoutWorker>.Instance);
        }
    }

    public FakeTimeProvider Time { get; }

    /// <summary>Pro's executor the originator sends through (task 2.8 opens its per-node circuit).</summary>
    public DefaultOriginateExecutor Executor { get; }

    public IClock Clock { get; }

    public TenantId Tenant { get; }

    /// <summary>The origin queue of every seeded drop.</summary>
    public EntityId QueueId => _queueId;

    public IConversationStore Store { get; }

    public ReplayAmiConnection Connection { get; } = new();

    public VerbaraServerPool Pool { get; }

    public IContactIdentityResolver Contacts { get; } = Substitute.For<IContactIdentityResolver>();

    public InMemoryTenantAuthConfigStore AuthConfig { get; } = new();

    public IAuditService Audit { get; } = Substitute.For<IAuditService>();

    public PlatformEventBus EventBus { get; } = new();

    public IClusterLeader Leader { get; }

    public RescueDialOutcomeObserver Observer { get; }

    /// <summary>The outcome applier: the observer's sink and the worker's deadline and escalation step (task 2.3).</summary>
    public CallbackRescueOutcomeApplier Applier { get; }

    /// <summary>The host options the rescue runs with (the design's defaults).</summary>
    public VoiceRescueOptions Rescue { get; } = new();

    /// <summary>Whether a linked call is still up, for the deadline rule (none is, unless a test says so).</summary>
    public FakeRescueCallLiveness CallLiveness { get; } = new();

    public CallbackOriginator Originator { get; }

    public CallbackRescueWorker Worker { get; }

    public IReadOnlyList<OriginateAction> Dials => Connection.Originates;

    /// <summary>
    /// The original as the bridge parks it when the agent's leg dies mid-call (<c>VoiceConversationBridge</c>, the save
    /// that moves it to WrapUp): owned by the agent, <c>pendingCallbackEval</c>, an abnormal agent leg, the customer's
    /// number and origin queue, and <c>UpdatedAt</c> = the drop, which the wrap-up timeout reads. The drop is now, of a call
    /// of a new contact that started 2 min earlier, unless the arguments say otherwise.
    /// </summary>
    public async Task<EntityId> SeedDroppedOriginalAsync(
        EntityId? contactId = null, DateTimeOffset? droppedAt = null, DateTimeOffset? createdAt = null, Action<Conversation>? mutate = null)
    {
        var now = droppedAt ?? Time.GetUtcNow();
        var original = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = Tenant,
            ContactId = contactId ?? EntityId.New(),
            Channel = ChannelType.Voice,
            State = ConversationState.WrapUp,
            Owner = ConversationOwner.ForAgent(EntityId.New()),
            CreatedAt = createdAt ?? now - TimeSpan.FromMinutes(2),
            UpdatedAt = now,
        };
        original.SetMetadata("pendingCallbackEval", "true");
        original.SetMetadata("agentLegAbnormal", "true");
        original.SetMetadata("callbackEvalSince", now.ToString("O", CultureInfo.InvariantCulture));
        original.SetMetadata("callbackNumber", CustomerNumber);
        original.SetMetadata("originQueueId", _queueId.Value);
        mutate?.Invoke(original);
        await Store.SaveAsync(original, CancellationToken.None);
        return original.ConversationId;
    }

    /// <summary>
    /// Moves fake time forward one second at a time; at every <see cref="SweepInterval"/> of fake time the rescue worker
    /// sweeps once and, when the rig has one, the wrap-up timeout worker runs its pass, as the two hosted workers do.
    /// </summary>
    public async Task RunAsync(TimeSpan duration, Func<Task>? afterEachSecond = null)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += TimeSpan.FromSeconds(1))
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            await LetTimersRunAsync();
            if (Time.GetUtcNow().ToUnixTimeSeconds() % (long)SweepInterval.TotalSeconds == 0)
            {
                await Worker.SweepOnceAsync(CancellationToken.None);
                if (_timeouts is not null)
                    await _timeouts.ProcessTimeoutsAsync(CancellationToken.None);
                await LetTimersRunAsync();
            }
            if (afterEachSecond is not null)
                await afterEachSecond();
        }
    }

    /// <summary>Delivers the capture's frames for the given dial (default: the last one sent).</summary>
    public async Task ReplayAsync(RescueCapture capture, int? dial = null)
    {
        Dials.Should().NotBeEmpty("a capture is replayed for an Originate the rescue sent");
        var sent = Dials[dial ?? Dials.Count - 1];
        await Connection.ReplayAsync(capture.For(sent));
        await LetTimersRunAsync();
    }

    /// <summary>Lets every timer, outcome delivery and row removal due by now run (the rig's causal signal).</summary>
    public Task SettleAsync() => LetTimersRunAsync();

    public Task<Conversation?> GetAsync(EntityId id) => Store.GetByIdAsync(Tenant, id, CancellationToken.None);

    /// <summary>Every rescue conversation (<c>direction=callback-rescue</c>) of the tenant, whatever its state.</summary>
    public async Task<IReadOnlyList<Conversation>> RescueRowsAsync()
    {
        var page = await Store.ListAsync(Tenant, new ConversationQuery { Page = 1, PageSize = 500 }, CancellationToken.None);
        return page.Items
            .Where(c => c.Metadata.TryGetValue("direction", out var d) && d == "callback-rescue")
            .ToList();
    }

    /// <summary>The metadata of every audit record with this action, in the order written.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> AuditsOf(string action) =>
        Audit.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditService.RecordAsync))
            .Select(c => c.GetArguments())
            .Where(a => a[2] is string recorded && recorded == action)
            .Select(a => a[10] as IReadOnlyDictionary<string, string> ?? new Dictionary<string, string>(StringComparer.Ordinal))
            .ToList();

    /// <summary>
    /// A voice bridge over the rig's store and pool, for the call-start link (<c>GetVar VERBARA_OUTBOUND_ID</c>, which the
    /// replay connection answers empty). A test that drives a whole call through it passes the contacts and queues the
    /// bridge reads when the call drops (rescue-callback-follow-ups task 1.2).
    /// </summary>
    public VoiceConversationBridge CreateBridge(
        ICallSessionManager sessions, IConversationStore? store = null, IContactStore? contactStore = null, IQueueStore? queues = null) =>
        new(sessions, Pool, store ?? Store, Contacts, contactStore ?? Substitute.For<IContactStore>(), Substitute.For<IAgentStore>(), queues ?? _queues,
            Substitute.For<IAgentCapacityService>(), EventBus, Leader, Clock, NullLogger<VoiceConversationBridge>.Instance, Time);

    /// <summary>A session of this pod, <c>Created</c> as a new one is, or moved to <paramref name="state"/>.</summary>
    public static CallSession Session(string sessionId, string linkedId, CallSessionState state = CallSessionState.Created)
    {
        var session = new CallSession(sessionId, linkedId, PrimaryNode, CallDirection.Inbound);
        if (state != CallSessionState.Created)
            SetState(session, state);                         // the session manager's own write; its setter is internal to the Sdk
        return session;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_State")]
    private static extern void SetState(CallSession session, CallSessionState state);

    /// <summary>
    /// Yields between steps. <see cref="FakeTimeProvider.Advance"/> runs due timer callbacks on the calling thread, so
    /// work the rescue schedules on <see cref="Time"/> has run by the time it returns; no wall-clock wait is used (the
    /// test tree's sync-fence guard). A fix that hands work to another thread exposes a causal signal for the rig to await.
    /// </summary>
    private async Task LetTimersRunAsync()
    {
        // The observer hands outcomes to the applier off the event loop, and the applier runs a due row-removal repeat on
        // the thread pool: both expose a causal "idle" signal, awaited here until neither has work left.
        for (var i = 0; i < 3; i++)
        {
            await Task.Yield();
            await Observer.WhenIdleAsync();
            await Applier.WhenIdleAsync();
        }
    }

    public void Dispose()
    {
        _timeouts?.Dispose();
        Worker.Dispose();
        Observer.Dispose();
        Applier.Dispose();
        EventBus.Dispose();
    }

    private sealed class FakeClock(TimeProvider time) : IClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}

/// <summary>
/// A settable <see cref="IRescueCallLiveness"/>: the state of each linked id's call, <see cref="RescueCallState.Gone"/> until
/// a test says otherwise. An unlinked row is asked by its dialed leg's channel id.
/// </summary>
internal sealed class FakeRescueCallLiveness : IRescueCallLiveness
{
    private readonly ConcurrentDictionary<string, RescueCallState> _states = new(StringComparer.Ordinal);

    public void Set(string linkedId, RescueCallState state) => _states[linkedId] = state;

    public Task<RescueCallState> GetCallStateAsync(string? linkedId, string channelId, CancellationToken ct) =>
        Task.FromResult(_states.GetValueOrDefault(string.IsNullOrEmpty(linkedId) ? channelId : linkedId));
}
