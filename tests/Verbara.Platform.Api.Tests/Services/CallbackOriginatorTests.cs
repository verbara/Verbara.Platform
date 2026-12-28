using System.Globalization;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Api.Tests.OutboundTrunk;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Pro.Dialer.Execution;
using Verbara.Sdk.Pro.Licensing;
using Verbara.Sdk.Pro.MultiTenant;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static Verbara.Platform.Api.Tests.OutboundTrunk.TrunkFakes;

namespace Verbara.Platform.Api.Tests.Services;

/// <summary>
/// W5b voice caller-rescue originator, split into a resolve step and a send step (rescue-callback-follows-the-dial-outcome
/// task 2.2, design D1, D2, D8). The resolve step returns a dial plan or a not-dialable reason and writes nothing. The send
/// step dials the customer DIRECTLY over the resolved trunk into the inbound <c>[stasis-queue]</c> contract, sets the
/// QUEUE_NAME + correlation + front-of-queue (QUEUE_PRIO) channel vars and <c>ActionId = ChannelId = "rescue-" + rescueId</c>,
/// persists a tracked Voice/Queued rescue Conversation under the worker's rescue id BEFORE the Originate (#759), registers
/// the dial with the outcome observer before it is sent, and classes the executor's result as accepted, unsent, uncertain
/// or refused by design D8's table.
/// </summary>
public sealed class CallbackOriginatorTests : IDisposable
{
    private const string Tenant = "t1";
    private const string DefaultTrunk = "pstn-default";
    private const string DefaultHost = "198.51.100.7";
    private static readonly TenantId TenantId = new(Tenant);

    private readonly IConversationStore _conversations = Substitute.For<IConversationStore>();
    private readonly IQueueStore _queues = Substitute.For<IQueueStore>();
    private readonly ITenantStore _tenants = Substitute.For<ITenantStore>();
    private readonly IContactIdentityResolver _contacts = Substitute.For<IContactIdentityResolver>();
    private readonly FakeOriginateExecutor _executor = new();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly FakeTrunkStore _trunks = new FakeTrunkStore()
        .Add(Tenant, IpTrunk(7, DefaultTrunk, DefaultHost))
        .Add(Tenant, IpTrunk(1, "premium-sip"))
        .Add(Tenant, AuthOnlyTrunk(4, "auth-only"));

    private readonly EntityId _queueId = EntityId.New();
    private readonly EntityId _rescuedFrom = EntityId.New();
    private readonly EntityId _originalContactId = EntityId.New();

    public CallbackOriginatorTests()
    {
        _clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        _queues.GetByIdAsync(TenantId, _queueId, Arg.Any<CancellationToken>())
            .Returns(new Queue { QueueId = _queueId, TenantId = TenantId, Name = "Support", CreatedAt = DateTimeOffset.UnixEpoch });
        _tenants.GetAsync(Tenant, Arg.Any<CancellationToken>())
            .Returns(new Tenant { TenantId = Tenant, Name = "T1", Options = new TenantOptions { OutboundCallerId = "+15558675309" } });
        _conversations.GetByIdAsync(TenantId, _rescuedFrom, Arg.Any<CancellationToken>())
            .Returns(new Conversation
            {
                ConversationId = _rescuedFrom, TenantId = TenantId, ContactId = _originalContactId,
                Channel = ChannelType.Voice, State = ConversationState.WrapUp, CreatedAt = DateTimeOffset.UnixEpoch,
            });
    }

    private readonly RecordingRescueDialRegistry _registry = new();
    private readonly EntityId _rescueId = EntityId.New();
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UnixEpoch + TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset Deadline = RescueDialEntry.DeadlineFor(StartedAt, TimeSpan.FromSeconds(30));

    private readonly List<LoggerFactory> _loggers = [];

    public void Dispose() => _loggers.ForEach(factory => factory.Dispose());

    private ILogger<CallbackOriginator> LoggerInto(LogRecordCapture logs)
    {
        _loggers.Add(new LoggerFactory([logs]));
        return _loggers[^1].CreateLogger<CallbackOriginator>();
    }

    private CallbackOriginator CreateService(
        FakeRouteStore? routes = null,
        string? defaultTrunk = DefaultTrunk,
        OriginateExecutorBase? executor = null,
        LogRecordCapture? logs = null) =>
        new(_conversations, _queues, _tenants, _contacts, executor ?? _executor, Resolver(routes, _trunks, defaultTrunk),
            _registry, _clock,
            logs is null ? NullLogger<CallbackOriginator>.Instance : LoggerInto(logs));

    private string DialId => "rescue-" + _rescueId.Value;

    private async Task<RescueDialPlan> PlanAsync(CallbackOriginator sut, string number = "+15551234567")
    {
        var resolution = await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, number, _queueId, CancellationToken.None);
        resolution.Plan.Should().NotBeNull("precondition: the rescue is dialable");
        return resolution.Plan!;
    }

    private async Task<RescueDialSendResult> DialAsync(CallbackOriginator sut, string number = "+15551234567", int attempt = 1)
    {
        var plan = await PlanAsync(sut, number);
        return await sut.SendRescueDialAsync(plan, _rescueId, attempt, StartedAt, Deadline, CancellationToken.None);
    }

    private Task AssertNothingWrittenOrSentAsync()
    {
        _executor.LastAction.Should().BeNull("the resolve step never sends");
        _registry.Registered.Should().BeEmpty("the resolve step registers nothing");
        return _conversations.DidNotReceive().SaveAsync(Arg.Any<Conversation>(), Arg.Any<CancellationToken>());
    }

    private async Task AssertRowRemovedAsync() =>
        await _conversations.Received(1).TryRemoveRescueRowAsync(
            TenantId, _rescueId,
            Arg.Is<IReadOnlyCollection<ConversationState>>(s => s.SequenceEqual(new[] { ConversationState.Queued })),
            false, Arg.Any<CancellationToken>());

    private async Task AssertRowKeptAsync() =>
        await _conversations.DidNotReceive().TryRemoveRescueRowAsync(
            Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<IReadOnlyCollection<ConversationState>>(), Arg.Any<bool>(),
            Arg.Any<CancellationToken>());

    private static IEnumerable<string> Vars(OriginateAction action) =>
        ((IHasExtraFields)action).GetExtraFields().Select(kv => kv.Value);

    // ── Resolve step: a plan or a not-dialable reason, and no write ───────────────────────────────────────────────────

    [Fact]
    public async Task ResolveRescueDialAsync_ShouldReturnAPlanAndWriteNothing_WhenTheRescueIsDialable()
    {
        var sut = CreateService();

        var resolution = await sut.ResolveRescueDialAsync(
            TenantId, _rescuedFrom, "+1 (555) 123-4567", _queueId, CancellationToken.None);

        resolution.NotDialable.Should().BeNull();
        resolution.EscalationReason.Should().BeNull();
        var plan = resolution.Plan!;
        plan.Tenant.Should().Be(TenantId);
        plan.OriginalId.Should().Be(_rescuedFrom);
        plan.DialNumber.Should().Be("+15551234567");
        plan.AsteriskQueue.Should().Be("t1-Support");
        plan.Target.Channel(plan.DialNumber).Should().Be($"PJSIP/t-7/sip:+15551234567@{DefaultHost}");
        plan.CallerId.Should().Be("+15558675309");
        plan.CsatMark.Should().BeFalse();
        await AssertNothingWrittenOrSentAsync();
    }

    [Fact]
    public async Task ResolveRescueDialAsync_ShouldReturnNoNumberOrQueue_WhenTheNumberNormalizesToNothing()
    {
        var sut = CreateService();

        var resolution = await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, "()-  ", _queueId, CancellationToken.None);

        resolution.Plan.Should().BeNull();
        resolution.NotDialable.Should().Be(RescueDialNotDialable.NoNumberOrQueue);
        resolution.EscalationReason.Should().Be("no_number_or_queue");
        await AssertNothingWrittenOrSentAsync();
    }

    [Fact]
    public async Task ResolveRescueDialAsync_ShouldReturnNoNumberOrQueue_WhenTheOriginQueueIsMissing()
    {
        _queues.GetByIdAsync(TenantId, _queueId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<Queue?>(null));
        var sut = CreateService();

        var resolution = await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, "+15551234567", _queueId, CancellationToken.None);

        resolution.Plan.Should().BeNull();
        resolution.EscalationReason.Should().Be("no_number_or_queue");
        await AssertNothingWrittenOrSentAsync();
    }

    [Fact]
    public async Task ResolveRescueDialAsync_ShouldReturnNoTrunk_WhenNoTrunkIsConfigured()
    {
        var sut = CreateService(defaultTrunk: null);

        var resolution = await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, "+15551234567", _queueId, CancellationToken.None);

        resolution.Plan.Should().BeNull();
        resolution.NotDialable.Should().Be(RescueDialNotDialable.NoTrunk);
        resolution.EscalationReason.Should().Be("no_trunk");
        await AssertNothingWrittenOrSentAsync();
    }

    [Fact]
    public async Task ResolveRescueDialAsync_ShouldReturnNoTrunk_WhenTheTrunkHasNoDialableHost()
    {
        var sut = CreateService(routes: new FakeRouteStore().Add(Tenant, Route(1, "+1", trunkId: 4)));

        var resolution = await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, "+15551234567", _queueId, CancellationToken.None);

        resolution.Plan.Should().BeNull();
        resolution.EscalationReason.Should().Be("no_trunk", "a trunk with no dialable host is not dialable (NotDialable)");
        await AssertNothingWrittenOrSentAsync();
    }

    [Fact]
    public async Task ResolveRescueDialAsync_ShouldPreferTheResolvedRouteTrunk_OverTheDefault()
    {
        var sut = CreateService(routes: new FakeRouteStore().Add(Tenant, Route(1, "+1", trunkId: 1)));

        var plan = await PlanAsync(sut, "+1 (555) 123-4567");

        plan.Target.Channel(plan.DialNumber).Should().Be("PJSIP/t-1/sip:+15551234567@203.0.113.10",
            "the endpoint id and an explicit sip: URI to the trunk host, never the trunk name");
    }

    // ── Send step: the action, the row, the registration ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task SendRescueDialAsync_ShouldDialTheCustomerIntoTheStasisQueue_WhenAccepted()
    {
        var sut = CreateService();

        var result = await DialAsync(sut, "+1 (555) 123-4567");

        result.State.Should().Be(RescueDialSendState.Accepted);
        result.SkipReason.Should().BeNull();
        var action = _executor.LastAction!;
        _executor.LastNode.Should().Be("primary");
        action.Channel.Should().Be($"PJSIP/t-7/sip:+15551234567@{DefaultHost}"); // the default trunk by name, normalized
        action.Context.Should().Be("stasis-queue");
        action.Exten.Should().Be("s");
        action.IsAsync.Should().BeTrue();
        action.Timeout.Should().Be(30_000, "the ring timeout the outcome classifier counts with");
        action.CallerId.Should().Be("+15558675309");
        _registry.Tracking.Should().Equal(DialId);
        await AssertRowKeptAsync();
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldSetTheActionIdAndTheChannelIdFromTheRescueId_WhenSending()
    {
        var sut = CreateService();

        await DialAsync(sut);

        var action = _executor.LastAction!;
        action.ActionId.Should().Be("rescue-" + _rescueId.Value);
        action.ChannelId.Should().Be("rescue-" + _rescueId.Value, "design D1: ActionId = ChannelId = \"rescue-\" + rescueId");
    }

    // The outcome deadline reads only the state Up as an answer (rescue-callback-follow-ups, design D6, premise P11). With
    // EarlyMedia a 183 with SDP puts the leg in Up, and runs the queue, before anybody answered.
    [Fact]
    public async Task SendRescueDialAsync_ShouldNeverSetEarlyMedia_WhenSending()
    {
        var sut = CreateService();

        await DialAsync(sut);

        _executor.LastAction.Should().NotBeNull();
        _executor.LastAction!.EarlyMedia.Should().BeNull("a leg with early media reads Up before the customer answers");
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldSetQueueNameAndRescueVars_WhenSending()
    {
        var sut = CreateService();

        await DialAsync(sut);

        var vars = Vars(_executor.LastAction!).ToList();
        vars.Should().Contain("QUEUE_NAME=t1-Support");
        vars.Should().Contain($"VERBARA_OUTBOUND_ID={_rescueId.Value}", "the bridge links the call to the rescue id's row");
        vars.Should().Contain("QUEUE_PRIO=10");
        vars.Should().Contain("TENANT_ID=t1");
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldCreateTheRescueConversationUnderTheRescueId_WhenSending()
    {
        var sut = CreateService();

        await DialAsync(sut, "+1 (555) 123-4567", attempt: 2);

        _executor.LastAction!.Channel.Should().Be($"PJSIP/t-7/sip:+15551234567@{DefaultHost}");
        await _conversations.Received(1).SaveAsync(
            Arg.Is<Conversation>(c => c != null &&
                c.ConversationId == _rescueId
                && c.TenantId == TenantId
                && c.Channel == ChannelType.Voice
                && c.State == ConversationState.Queued
                && c.Owner == null
                && c.QueuePriority == -1
                && c.ContactId == _originalContactId
                && c.Metadata["direction"] == "callback-rescue"
                && c.Metadata["rescuedFrom"] == _rescuedFrom.Value
                && c.Metadata["callbackAttempts"] == "2"
                && c.Metadata["rescueDialedNumber"] == "+15551234567"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldResolveTheContactByNumber_WhenTheOriginalConversationIsGone()
    {
        var resolvedContactId = EntityId.New();
        _conversations.GetByIdAsync(TenantId, _rescuedFrom, Arg.Any<CancellationToken>()).Returns((Conversation?)null);
        _contacts.ResolveAsync(TenantId, Arg.Any<ChannelAddress>(), Arg.Any<CancellationToken>())
            .Returns(new Contact { ContactId = resolvedContactId, TenantId = TenantId, CreatedAt = DateTimeOffset.UnixEpoch });
        var sut = CreateService();

        await DialAsync(sut);

        await _conversations.Received(1).SaveAsync(
            Arg.Is<Conversation>(c => c != null && c.ContactId == resolvedContactId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldSaveTheRescueConversationAndRegisterTheDialBeforeTheOriginate_WhenDialing()
    {
        // callback-rescue-links-its-conversation (#759): the bridge links the call at CallStarted, which arrives while
        // the Originate is still in flight, so the row must already exist when the dial goes out; and the outcome may
        // beat the action response (design D1, D2), so the routing entry must exist too.
        var savedBeforeOriginate = false;
        var registeredBeforeOriginate = false;
        _executor.OnExecute = () =>
        {
            savedBeforeOriginate = _conversations.ReceivedCalls()
                .Any(c => c.GetMethodInfo().Name == nameof(IConversationStore.SaveAsync));
            registeredBeforeOriginate = _registry.Registered.Count == 1;
        };
        var sut = CreateService();

        await DialAsync(sut);

        savedBeforeOriginate.Should().BeTrue("the rescue conversation is persisted before the Originate is sent");
        registeredBeforeOriginate.Should().BeTrue("the dial is registered with the observer before the Originate is sent");
        await _conversations.Received(1).SaveAsync(Arg.Any<Conversation>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldRegisterTheEntryFromThePersistedAttempt_WhenDialing()
    {
        var sut = CreateService();

        await DialAsync(sut, attempt: 3);

        var entry = _registry.Registered.Should().ContainSingle().Subject;
        entry.Tenant.Should().Be(TenantId);
        entry.OriginalId.Should().Be(_rescuedFrom);
        entry.RescueId.Should().Be(_rescueId);
        entry.Attempt.Should().Be(3);
        entry.ActionId.Should().Be(DialId);
        entry.ChannelId.Should().Be(DialId);
        entry.StartedAt.Should().Be(StartedAt);
        entry.Deadline.Should().Be(Deadline);
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldDialThePlanWithoutResolvingAgain_WhenTheConfigurationChangedAfterTheResolve()
    {
        var sut = CreateService();
        var plan = await PlanAsync(sut);
        _queues.ClearReceivedCalls();
        _tenants.ClearReceivedCalls();
        // The trunk and the queue change between the two steps: the send dials what was resolved.
        _queues.GetByIdAsync(TenantId, _queueId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<Queue?>(null));
        var edited = plan with { Target = new Verbara.Platform.Api.Services.OutboundTrunk.DialableTrunkTarget(9, "t-9", "192.0.2.9") };

        var result = await sut.SendRescueDialAsync(edited, _rescueId, 1, StartedAt, Deadline, CancellationToken.None);

        result.State.Should().Be(RescueDialSendState.Accepted);
        _executor.LastAction!.Channel.Should().Be("PJSIP/t-9/sip:+15551234567@192.0.2.9");
        await _queues.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default!, default);
        await _tenants.DidNotReceiveWithAnyArgs().GetAsync(default!, default);
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldStringifyTheAttemptInvariant_WhenSending()
    {
        const int attempts = 3;
        var sut = CreateService();

        await DialAsync(sut, attempt: attempts);

        await _conversations.Received(1).SaveAsync(
            Arg.Is<Conversation>(c => c != null && c.Metadata["callbackAttempts"] == attempts.ToString(CultureInfo.InvariantCulture)),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendRescueDialAsync_ShouldLeaveTheObserverTrackingOnlyAnAcceptedDial_WhenRegisteredWithTheRealObserver(bool accepted)
    {
        // The production registry: the observer keeps the entry of a dial that may still produce an outcome, and the
        // send step makes it forget a dial that placed no call (task 2.1's Forget, called here).
        if (!accepted)
            _executor.Result = new OriginateResult(false, null, "refused");
        var pool = new Verbara.Sdk.Live.Server.VerbaraServerPool(Substitute.For<Verbara.Sdk.Ami.Connection.IAmiConnectionFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        using var observer = new RescueDialOutcomeObserver(
            pool, new UnappliedRescueDialOutcomeSink(), Microsoft.Extensions.Options.Options.Create(new VoiceRescueOptions()),
            TimeProvider.System, NullLogger<RescueDialOutcomeObserver>.Instance);
        var sut = new CallbackOriginator(
            _conversations, _queues, _tenants, _contacts, _executor, Resolver(null, _trunks, DefaultTrunk), observer, _clock,
            NullLogger<CallbackOriginator>.Instance);
        var plan = await PlanAsync(sut);

        var result = await sut.SendRescueDialAsync(plan, _rescueId, 1, StartedAt, Deadline, CancellationToken.None);

        result.State.Should().Be(accepted ? RescueDialSendState.Accepted : RescueDialSendState.Refused);
        observer.IsTracking(DialId).Should().Be(accepted);
    }

    // ── Send step: design D8's table, one case per OriginateSkipReason of Pro 2.36.0-pro ─────────────────────────────

    [Fact]
    public async Task SendRescueDialAsync_ShouldReturnUnsentAndRemoveTheRow_WhenTheLicenseGuardBlocksTheDial()
    {
        // The real spend-point guard of OriginateExecutorBase (Pro/ADR-0016) refuses before ExecuteCoreAsync.
        var guard = Substitute.For<ILicenseGuard>();
        guard.CanExecute(Arg.Any<LicenseFeature>()).Returns(new LicenseGuardResult(false, LicenseBlockReason.NotLicensed));
        var licensed = new FakeOriginateExecutor(guard);
        var sut = CreateService(executor: licensed);

        var result = await DialAsync(sut);

        result.State.Should().Be(RescueDialSendState.Unsent);
        result.SkipReason.Should().Be(OriginateSkipReason.LicenseBlocked);
        licensed.LastAction.Should().BeNull("precondition: the guard refused before the core");
        _registry.Forgotten.Should().Equal(DialId);
        _registry.Tracking.Should().BeEmpty();
        await AssertRowRemovedAsync();
    }

    [Theory]
    [InlineData(OriginateSkipReason.TrunkUnhealthy)]
    [InlineData(OriginateSkipReason.CircuitBreakerOpen)]
    public async Task SendRescueDialAsync_ShouldReturnUnsentAndRemoveTheRow_WhenTheExecutorSkipsBeforeTheSend(OriginateSkipReason skip)
    {
        _executor.Result = new OriginateResult(false, null, skip.ToString()) { SkipReason = skip };
        var sut = CreateService();

        var result = await DialAsync(sut);

        result.State.Should().Be(RescueDialSendState.Unsent);
        result.SkipReason.Should().Be(skip);
        _registry.Forgotten.Should().Equal(DialId);
        await AssertRowRemovedAsync();
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldReturnUncertainAndKeepTheRow_WhenTheSendFailedAfterWrite()
    {
        _executor.Result = new OriginateResult(false, null, "socket reset") { SkipReason = OriginateSkipReason.FailedAfterWrite };
        var sut = CreateService();

        var result = await DialAsync(sut);

        result.State.Should().Be(RescueDialSendState.Uncertain);
        result.SkipReason.Should().Be(OriginateSkipReason.FailedAfterWrite);
        _registry.Tracking.Should().Equal([DialId], "the call may exist, so its outcome must still route");
        await AssertRowKeptAsync();
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldReturnRefusedAndRemoveTheRow_WhenAsteriskRefusesTheAction()
    {
        _executor.Result = new OriginateResult(false, null, "trunk-down");
        var sut = CreateService();

        var result = await DialAsync(sut);

        result.State.Should().Be(RescueDialSendState.Refused);
        result.SkipReason.Should().BeNull();
        result.Error.Should().Be("trunk-down");
        _registry.Forgotten.Should().Equal(DialId);
        await AssertRowRemovedAsync();
        await _conversations.DidNotReceive().DeleteIfNoMessagesAsync(
            Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldReturnRefused_WhenTheRefusedRowCannotBeRemoved()
    {
        _executor.Result = new OriginateResult(false, null, "trunk-down");
        _conversations.TryRemoveRescueRowAsync(
                Arg.Any<TenantId>(), Arg.Any<EntityId>(), Arg.Any<IReadOnlyCollection<ConversationState>>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("db down"));
        var sut = CreateService();

        var result = await DialAsync(sut);

        result.State.Should().Be(RescueDialSendState.Refused, "a failed cleanup is logged, never thrown into the rescue worker");
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldReturnUncertainAndKeepTheRow_WhenTheExecutorThrows()
    {
        // The channel may exist after a thrown Originate (the Sdk's action-response timeout); deleting a row the bridge
        // is about to link would bring the duplicate back.
        _executor.Throw = new TimeoutException("ami timeout");
        var sut = CreateService();

        var result = await DialAsync(sut);

        result.State.Should().Be(RescueDialSendState.Uncertain);
        result.Error.Should().Be("ami timeout");
        _registry.Tracking.Should().Equal(DialId);
        await _conversations.Received(1).SaveAsync(Arg.Any<Conversation>(), Arg.Any<CancellationToken>());
        await AssertRowKeptAsync();
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldReturnUncertainAndKeepTheRow_WhenTheExecutorThrowsANonCallerCancellation()
    {
        _executor.Throw = new OperationCanceledException("the AMI connection's own token");
        var sut = CreateService();

        var result = await DialAsync(sut);

        result.State.Should().Be(RescueDialSendState.Uncertain);
        _registry.Tracking.Should().Equal(DialId);
        await AssertRowKeptAsync();
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldReturnUncertainAndKeepTheRow_WhenTheCallerCancelsDuringTheSend()
    {
        // Design D8: the caller's cancellation is uncertain as well (the action may be on the wire).
        using var cancel = new CancellationTokenSource();
        _executor.OnExecute = cancel.Cancel;
        _executor.ThrowWhenCancelled = true;
        var sut = CreateService();
        var plan = await PlanAsync(sut);

        var result = await sut.SendRescueDialAsync(plan, _rescueId, 1, StartedAt, Deadline, cancel.Token);

        result.State.Should().Be(RescueDialSendState.Uncertain);
        _registry.Tracking.Should().Equal(DialId);
        await AssertRowKeptAsync();
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldReturnUncertainAndKeepTheRow_WhenTheSkipReasonIsNotNamedByTheTable()
    {
        const OriginateSkipReason later = (OriginateSkipReason)int.MaxValue;   // a member a later Pro could add
        _executor.Result = new OriginateResult(false, null, "new reason") { SkipReason = later };
        var sut = CreateService();

        var result = await DialAsync(sut);

        result.State.Should().Be(RescueDialSendState.Uncertain, "an unnamed reason may have placed a call: it stays counted");
        _registry.Tracking.Should().Equal(DialId);
        await AssertRowKeptAsync();
    }

    [Fact]
    public void NamedStateOf_ShouldNameEveryOriginateSkipReason_WhenProAddsAMember()
    {
        // Guard: a Pro bump that adds a skip reason fails here until design D8's table names it.
        var unnamed = Enum.GetValues<OriginateSkipReason>().Where(r => RescueDialSkipReasons.NamedStateOf(r) is null).ToList();

        unnamed.Should().BeEmpty("every OriginateSkipReason is classed by design D8's table, not by the uncertain fallback");
        Enum.GetValues<OriginateSkipReason>().Should().BeEquivalentTo(new[]
        {
            OriginateSkipReason.LicenseBlocked, OriginateSkipReason.TrunkUnhealthy,
            OriginateSkipReason.CircuitBreakerOpen, OriginateSkipReason.FailedAfterWrite,
        }, "the table below was written against Pro 2.36.0-pro's members");
        RescueDialSkipReasons.StateOf(OriginateSkipReason.LicenseBlocked).Should().Be(RescueDialSendState.Unsent);
        RescueDialSkipReasons.StateOf(OriginateSkipReason.TrunkUnhealthy).Should().Be(RescueDialSendState.Unsent);
        RescueDialSkipReasons.StateOf(OriginateSkipReason.CircuitBreakerOpen).Should().Be(RescueDialSendState.Unsent);
        RescueDialSkipReasons.StateOf(OriginateSkipReason.FailedAfterWrite).Should().Be(RescueDialSendState.Uncertain);
        RescueDialSkipReasons.StateOf((OriginateSkipReason)int.MaxValue).Should().Be(RescueDialSendState.Uncertain);
    }

    // ── Logs (rescue-callback-follow-ups task 1.2, design D7): the last four digits, never the number ─────────────────

    private static void AssertOnlyTheLastFourDigitsLogged(LogRecordCapture logs, int eventId)
    {
        var record = logs.Records.Should().ContainSingle(r => r.EventId.Id == eventId).Subject;
        record.Message.Should().NotContain("15551234567", "a rescue log carries no customer number in clear");
        record.Message.Should().Contain("4567");
        record.StateValues.Should().Contain("NumberLast4=4567").And.NotContain(v => v.StartsWith("Number=", StringComparison.Ordinal));
        logs.RecordsContaining("5551234567").Should().BeEmpty("no other record of the dial carries it either");
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldLogOnlyTheLastFourDigits_WhenTheDialIsUnsent()
    {
        using var logs = new LogRecordCapture();
        _executor.Result = new OriginateResult(false, null, "circuit open") { SkipReason = OriginateSkipReason.CircuitBreakerOpen };
        var sut = CreateService(logs: logs);

        await DialAsync(sut);

        AssertOnlyTheLastFourDigitsLogged(logs, eventId: 9158);
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldLogOnlyTheLastFourDigits_WhenTheDialIsUncertain()
    {
        using var logs = new LogRecordCapture();
        _executor.Result = new OriginateResult(false, null, "socket reset") { SkipReason = OriginateSkipReason.FailedAfterWrite };
        var sut = CreateService(logs: logs);

        await DialAsync(sut);

        AssertOnlyTheLastFourDigitsLogged(logs, eventId: 9159);
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldLogOnlyTheLastFourDigits_WhenTheDialIsRejected()
    {
        using var logs = new LogRecordCapture();
        _executor.Result = new OriginateResult(false, null, "trunk-down");
        var sut = CreateService(logs: logs);

        await DialAsync(sut);

        AssertOnlyTheLastFourDigitsLogged(logs, eventId: 9154);
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldLogOnlyTheLastFourDigits_WhenTheDialThrew()
    {
        using var logs = new LogRecordCapture();
        _executor.Throw = new TimeoutException("ami timeout");
        var sut = CreateService(logs: logs);

        await DialAsync(sut);

        AssertOnlyTheLastFourDigitsLogged(logs, eventId: 9153);
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldLogOnlyTheLastFourDigits_WhenTheDialIsAccepted()
    {
        using var logs = new LogRecordCapture();
        var sut = CreateService(logs: logs);

        await DialAsync(sut);

        AssertOnlyTheLastFourDigitsLogged(logs, eventId: 9155);
    }

    [Fact]
    public async Task ResolveRescueDialAsync_ShouldLogOnlyTheLastFourDigits_WhenNoTrunkIsConfigured()
    {
        using var logs = new LogRecordCapture();
        var sut = CreateService(defaultTrunk: null, logs: logs);

        await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, "+15551234567", _queueId, CancellationToken.None);

        AssertOnlyTheLastFourDigitsLogged(logs, eventId: 9152);
    }

    // Spec outbound-trunk-dialing, scenario "A rescue over a non-dialable trunk is not attempted".
    [Fact]
    public async Task ResolveRescueDialAsync_ShouldWarnNamingTheTrunk_WhenTheTrunkHasNoDialableHost()
    {
        using var logs = new LogRecordCapture();
        var sut = CreateService(defaultTrunk: "auth-only", logs: logs);

        var resolution = await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, "+15551234567", _queueId, CancellationToken.None);

        resolution.NotDialable.Should().Be(RescueDialNotDialable.NoTrunk);
        var record = logs.Records.Should().ContainSingle().Subject;
        record.Level.Should().Be(LogLevel.Warning);
        record.EventId.Id.Should().Be(9156);
        record.Message.Should().Contain("trunk 4 ").And.Contain(_rescuedFrom.Value);
        await AssertNothingWrittenOrSentAsync();
    }

    [Theory]
    [InlineData("1234")]
    [InlineData("+911")]
    public async Task ResolveRescueDialAsync_ShouldLogNothingOfTheNumber_WhenItHasFourDigitsOrFewer(string number)
    {
        using var logs = new LogRecordCapture();
        var sut = CreateService(defaultTrunk: null, logs: logs);

        await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, number, _queueId, CancellationToken.None);

        logs.Records.Should().ContainSingle(r => r.EventId.Id == 9152).Which.StateValues.Should().Contain("NumberLast4=");
        logs.RecordsContaining(number.TrimStart('+')).Should().BeEmpty("four digits are the whole number");
    }

    [Theory]
    [InlineData("1234", 9155)]                                // accepted
    [InlineData("+911", 9155)]
    [InlineData("1234", 9153)]                                // the send threw
    [InlineData("1234", 9154)]                                // refused
    [InlineData("1234", 9158)]                                // unsent
    [InlineData("1234", 9159)]                                // uncertain
    public async Task SendRescueDialAsync_ShouldLogNothingOfTheNumber_WhenItHasFourDigitsOrFewer(string number, int eventId)
    {
        using var logs = new LogRecordCapture();
        _executor.Throw = eventId == 9153 ? new TimeoutException("ami timeout") : null;
        _executor.Result = eventId switch
        {
            9154 => new OriginateResult(false, null, "trunk-down"),
            9158 => new OriginateResult(false, null, "circuit open") { SkipReason = OriginateSkipReason.CircuitBreakerOpen },
            9159 => new OriginateResult(false, null, "socket reset") { SkipReason = OriginateSkipReason.FailedAfterWrite },
            _ => _executor.Result,
        };
        var sut = CreateService(logs: logs);

        await DialAsync(sut, number);

        logs.Records.Should().ContainSingle(r => r.EventId.Id == eventId).Which.StateValues.Should().Contain("NumberLast4=");
    }

    [Fact]
    public async Task ResolveRescueDialAsync_ShouldLogNoDigits_WhenTheNumberIsShorterThanFour()
    {
        using var logs = new LogRecordCapture();
        var sut = CreateService(defaultTrunk: null, logs: logs);

        await sut.ResolveRescueDialAsync(TenantId, _rescuedFrom, "911", _queueId, CancellationToken.None);

        logs.Records.Should().ContainSingle(r => r.EventId.Id == 9152).Which.Message.Should().NotContain("back 911");
    }

    private sealed class FakeOriginateExecutor(ILicenseGuard? guard = null) : OriginateExecutorBase(guard)
    {
        public OriginateAction? LastAction;
        public string? LastNode;
        public OriginateResult Result = new(true, "act-1", null);
        public Exception? Throw;
        public Action? OnExecute;
        public bool ThrowWhenCancelled;

        // Pro/ADR-0016: the spend-point license check lives on the non-virtual ExecuteAsync
        // template method; derived executors override ExecuteCoreAsync. With no guard the base
        // allows through to this core unchanged.
        protected override ValueTask<OriginateResult> ExecuteCoreAsync(OriginateAction action, string nodeId, CancellationToken ct)
        {
            LastAction = action;
            LastNode = nodeId;
            OnExecute?.Invoke();
            if (ThrowWhenCancelled)
                ct.ThrowIfCancellationRequested();
            if (Throw is not null)
                throw Throw;
            return ValueTask.FromResult(Result);
        }
    }
}
