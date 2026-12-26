using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.Dialer.Execution;
using Verbara.Sdk.Pro.MultiTenant;
using OriginateResult = Verbara.Sdk.Pro.Dialer.Execution.OriginateResult;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static Verbara.Platform.Api.Tests.OutboundTrunk.TrunkFakes;
using Verbara.Platform.Api.Tests.OutboundTrunk;

namespace Verbara.Platform.Api.Tests.Services;

/// <summary>
/// callback-rescue-links-its-conversation (issue #759): the rescue originator and the voice bridge run together against
/// one in-memory conversation store, and the call's start and queue entry reach the bridge while the originator is still
/// inside its Originate — the order the lab measured 9/9 on v2.41.3. The call must end up on the rescue conversation
/// only.
/// </summary>
public sealed class CallbackRescueLinksItsConversationTests
{
    private const string Tenant = "t1";
    private const string LinkedId = "1796408789.32";
    private const string CustomerLeg = "PJSIP/t-7-00000001";
    private static readonly TenantId TenantId = new(Tenant);

    private readonly InMemoryConversationStore _store = new();
    private readonly IQueueStore _queues = Substitute.For<IQueueStore>();
    private readonly ITenantStore _tenants = Substitute.For<ITenantStore>();
    private readonly IContactIdentityResolver _contacts = Substitute.For<IContactIdentityResolver>();
    private readonly ICallSessionManager _sessions = Substitute.For<ICallSessionManager>();
    private readonly IAmiConnection _ami = Substitute.For<IAmiConnection>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly EntityId _queueId = EntityId.New();
    private readonly EntityId _rescuedFrom = EntityId.New();
    private readonly EntityId _originalContactId = EntityId.New();
    private readonly EntityId _tenantOwnContactId = EntityId.New();

    public CallbackRescueLinksItsConversationTests()
    {
        _clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        _queues.GetByIdAsync(TenantId, _queueId, Arg.Any<CancellationToken>())
            .Returns(new Queue { QueueId = _queueId, TenantId = TenantId, Name = "Support", CreatedAt = DateTimeOffset.UnixEpoch });
        _queues.ListAsync(Arg.Any<TenantId>(), Arg.Any<PagedQuery>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<Queue>([], 0, 1, 500));
        _tenants.GetAsync(Tenant, Arg.Any<CancellationToken>())
            .Returns(new Tenant { TenantId = Tenant, Name = "T1", Options = new TenantOptions { OutboundCallerId = "+15558675309" } });
        // A duplicate created from the originated leg's caller id would land on the tenant's own number.
        _contacts.ResolveAsync(TenantId, Arg.Any<ChannelAddress>(), Arg.Any<CancellationToken>())
            .Returns(new Contact { ContactId = _tenantOwnContactId, TenantId = TenantId, CreatedAt = DateTimeOffset.UnixEpoch });
    }

    [Fact]
    public async Task SendRescueDialAsync_ShouldTrackTheCallOnTheRescueConversationOnly_WhenTheCallReachesTheBridgeBeforeTheOriginateReturns()
    {
        await _store.SaveAsync(new Conversation
        {
            ConversationId = _rescuedFrom, TenantId = TenantId, ContactId = _originalContactId,
            Channel = ChannelType.Voice, State = ConversationState.WrapUp, CreatedAt = DateTimeOffset.UnixEpoch,
        }, CancellationToken.None);

        var serverPool = new VerbaraServerPool(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);
        serverPool.AddExistingServer("primary", new VerbaraServer(_ami, NullLogger<VerbaraServer>.Instance));
        var bridge = new VoiceConversationBridge(
            _sessions, serverPool, _store, _contacts, Substitute.For<IContactStore>(), Substitute.For<IAgentStore>(), _queues,
            Substitute.For<IAgentCapacityService>(), new PlatformEventBus(), Leader(), _clock,
            NullLogger<VoiceConversationBridge>.Instance);
        var session = new CallSession("s-rescue", LinkedId, "primary", CallDirection.Inbound);
        _sessions.GetById("s-rescue").Returns(session);

        string? outboundId = null;
        var executor = new RacingOriginateExecutor(async action =>
        {
            // The customer's leg exists as soon as Asterisk accepts the dial: CallStarted reaches the bridge while the
            // originator still awaits the Originate (it returns only once the customer answers), then the answered call
            // enters the origin queue.
            outboundId = VarOf(action, "VERBARA_OUTBOUND_ID");
            StubGetVar("VERBARA_OUTBOUND_ID", outboundId);
            StubGetVar("TENANT_ID", Tenant);
            await bridge.LinkOutboundCallAsync(session, CustomerLeg);
            await bridge.HandleEventAsync(new CallQueuedEvent("s-rescue", "primary", _clock.UtcNow, "t1-Support", 1));
        });
        var originator = new CallbackOriginator(
            _store, _queues, _tenants, _contacts, executor, Resolver(null, Trunks(), "pstn-default"),
            new RecordingRescueDialRegistry(), _clock, NullLogger<CallbackOriginator>.Instance);

        var resolution = await originator.ResolveRescueDialAsync(
            TenantId, _rescuedFrom, "+15551234567", _queueId, CancellationToken.None);
        var sent = await originator.SendRescueDialAsync(
            resolution.Plan!, EntityId.New(), 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1), CancellationToken.None);

        sent.State.Should().Be(RescueDialSendState.Accepted);
        outboundId.Should().NotBeNull();
        var all = await _store.ListAsync(TenantId, new ConversationQuery { Page = 1, PageSize = 50 }, CancellationToken.None);
        all.Items.Where(c => c.ConversationId != _rescuedFrom).Should().ContainSingle(
            "one rescue callback is one conversation; the bridge must not create a second one for the same call");
        var tracked = await _store.FindByVoiceLinkedIdAsync(TenantId, LinkedId, CancellationToken.None);
        tracked.Should().NotBeNull();
        tracked!.ConversationId.Value.Should().Be(outboundId, "the call is tracked on the conversation its leg names");
        tracked.ContactId.Should().Be(_originalContactId);
        tracked.Metadata.Should().Contain("direction", "callback-rescue");
        tracked.Metadata.Should().Contain("rescuedFrom", _rescuedFrom.Value);
        tracked.Metadata.Should().Contain("callbackAttempts", "1");
    }

    private static FakeTrunkStore Trunks() => new FakeTrunkStore().Add(Tenant, IpTrunk(7, "pstn-default", "198.51.100.7"));

    private static IClusterLeader Leader()
    {
        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(true);
        leader.Resource.Returns(VoiceLeaderResources.AmiOwner);
        return leader;
    }

    private static string? VarOf(OriginateAction action, string name) =>
        ((IHasExtraFields)action).GetExtraFields()
            .Select(kv => kv.Value)
            .FirstOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    private void StubGetVar(string variable, string? value)
    {
#pragma warning disable CA2012 // ValueTask in NSubstitute setup
        _ami.SendActionAsync<GetVarResponse>(
                Arg.Is<ManagerAction>(a => a is GetVarAction && ((GetVarAction)a).Variable == variable),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<GetVarResponse>(new GetVarResponse
            {
                Response = string.IsNullOrEmpty(value) ? "Error" : "Success",
                Value = value,
            }));
#pragma warning restore CA2012
    }

    /// <summary>An Originate that lets the call reach the bridge before it returns success.</summary>
    private sealed class RacingOriginateExecutor(Func<OriginateAction, Task> duringOriginate) : OriginateExecutorBase
    {
        protected override async ValueTask<OriginateResult> ExecuteCoreAsync(OriginateAction action, string nodeId, CancellationToken ct)
        {
            await duringOriginate(action).ConfigureAwait(false);
            return new OriginateResult(true, "act-1", null);
        }
    }
}
