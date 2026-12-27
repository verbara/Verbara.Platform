using System.Globalization;
using System.Reflection;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.InMemory;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 1.2, groups "callback number of a dropped rescue call", "a holder the earlier image
/// left" and "a count of the same drop" (design D12 and D5): a rescue call that drops is called back on the number the
/// rescue dialed, never on the caller id its leg announced, which is the tenant's own outbound number. The real worker,
/// originator, observer, applier and voice bridge run over one detached InMemory conversation store
/// (<see cref="RescueReplayRig"/>).
/// </summary>
public sealed class RescueCallbackNumberTests
{
    private const string ByNumber = "task 2.8 dials the number the rescue row carries";
    private const string ByHolder = "task 2.8 never dials a holder of a rescue call";
    private const string AsteriskUniqueId = "1766700000.12";

    // ─── Callback number of a dropped rescue call (design D12) ────────────────────────────────────────────────────

    [RedFirstFact(ByNumber)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldCallTheCustomerBackAsAttemptOne_WhenTheRescueLegCarriesTheTenantOutboundCallerId()
    {
        using var world = new RescueCallWorld();

        await world.DialAndDropRescueCallAsync(RescueCallWorld.OutboundNumber);
        await world.RunGraceAsync();

        await world.AssertSecondDialReachesTheCustomerAsAttemptOneAsync();
    }

    [RedFirstFact(ByNumber)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldCallTheCustomerBackAsAttemptOne_WhenTheRescueLegAnnouncedUnknown()
    {
        using var world = new RescueCallWorld();

        await world.DialAndDropRescueCallAsync("<unknown>");
        await world.RunGraceAsync();

        await world.AssertSecondDialReachesTheCustomerAsAttemptOneAsync();
    }

    [RedFirstFact(ByNumber)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldCallTheCustomerBackAsAttemptOne_WhenTheCallStartedReadMissed()
    {
        using var world = new RescueCallWorld();

        var drop = await world.DialAndDropRescueCallAsync(RescueCallWorld.OutboundNumber, callStartedReadMisses: true);
        await world.RunGraceAsync();

        using var scope = new AssertionScope();
        drop.LinkedAtQueueEntry.Should().Equal([drop.RescueId.Value],
            "the call's linked id names its rescue row, so the queue entry links that row and creates no second conversation");
        (await world.HoldersOfAsync(drop.LinkedId)).Should().Equal(drop.RescueId.Value);
        await world.AssertSecondDialReachesTheCustomerAsAttemptOneAsync();
    }

    // At the unfixed HEAD these two place no call: the stamped attempt has already reached the cap, so they are red on the
    // reason only. The missing Originate is what they guard once task 2.3 resets that count.
    [RedFirstFact(ByNumber)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldEscalateNoNumberAndPlaceNoCall_WhenTheRescueRowPredatesTheDialedNumberKey()
    {
        using var world = new RescueCallWorld();
        world.Rig.AuthConfig.SeedVoiceCallbackMaxRetries(world.Rig.Tenant.Value, 0);
        var row = await world.SeedAsync(
            ConversationState.Active, RescueCallWorld.CustomerNumber, RescueRowOfTheEarlierImage, pending: false);

        await world.DropAsync(row, RescueCallWorld.OutboundNumber);
        await world.RunGraceAsync();

        await world.AssertEscalatedNoNumberWithNoCallAsync(row);
    }

    [RedFirstFact(ByNumber)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldEscalateNoNumberAndPlaceNoCall_WhenTheEarlierBridgeAlreadyStampedTheCallerId()
    {
        using var world = new RescueCallWorld();
        world.Rig.AuthConfig.SeedVoiceCallbackMaxRetries(world.Rig.Tenant.Value, 0);
        var row = await world.SeedAsync(ConversationState.WrapUp, RescueCallWorld.CustomerNumber, c =>
        {
            RescueRowOfTheEarlierImage(c);
            c.SetMetadata("callbackNumber", RescueCallWorld.OutboundNumber);
        });

        await world.RunGraceAsync();

        await world.AssertEscalatedNoNumberWithNoCallAsync(row);
    }

    [RedFirstFact(ByHolder)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldStampNoCallbackNumber_WhenAHolderOfARescueCallDrops()
    {
        using var world = new RescueCallWorld();
        var holder = await world.SeedAsync(
            ConversationState.Active, RescueCallWorld.OutboundNumber, c => c.VoiceLinkedId = NewRescueLinkedId(), pending: false);

        await world.DropAsync(holder, RescueCallWorld.OutboundNumber);
        var stamped = (await world.Rig.GetAsync(holder))!.Metadata;
        await world.RunGraceAsync();

        using var scope = new AssertionScope();
        stamped.Should().Contain("agentLegAbnormal", "true").And.Contain("originQueueId", world.Rig.QueueId.Value);
        stamped.Should().NotContainKey("callbackNumber", "the leg's caller id is the tenant's own number, not the customer's");
        await world.AssertEscalatedNoNumberWithNoCallAsync(holder);
    }

    // ─── A holder of a rescue call the earlier image left (design D12) ────────────────────────────────────────────

    [RedFirstFact(ByHolder)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldEscalateNoNumberAndPlaceNoCall_WhenTheEarlierImageAlreadyStampedAHolder()
    {
        using var world = new RescueCallWorld();
        var holder = await world.SeedAsync(ConversationState.WrapUp, RescueCallWorld.OutboundNumber, StampedHolder);

        await world.RunGraceAsync();

        await world.AssertEscalatedNoNumberWithNoCallAsync(holder);
    }

    [RedFirstFact(ByHolder)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldEscalateNoNumberAndNotCancel_WhenAStampedHoldersContactHasANewerOpenConversation()
    {
        using var world = new RescueCallWorld();
        var holder = await world.SeedAsync(ConversationState.WrapUp, RescueCallWorld.OutboundNumber, StampedHolder);
        await world.Rig.RunAsync(RescueReplayRig.SweepInterval);
        await world.SeedAsync(
            ConversationState.Active, RescueCallWorld.OutboundNumber, c => c.VoiceLinkedId = AsteriskUniqueId, pending: false);

        await world.RunGraceAsync();

        using var scope = new AssertionScope();
        world.Rig.AuditsOf("conversation.callback.cancelled").Should().BeEmpty(
            "the holder's contact is whoever owns the outbound number, so its other conversation is not this customer's return");
        await world.AssertEscalatedNoNumberWithNoCallAsync(holder);
    }

    [RedFirstFact(ByHolder)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldEscalateNoNumberAgain_WhenASupervisorReArmsAStampedHolder()
    {
        using var world = new RescueCallWorld();
        var holder = await world.SeedAsync(ConversationState.WrapUp, RescueCallWorld.OutboundNumber, c =>
        {
            StampedHolder(c);
            c.SetMetadata(CallbackRescueKeys.CallbackStuck, "true");
            c.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true");
            c.SetMetadata(CallbackRescueKeys.CallbackAttempts, "3");
        }, pending: false);

        var reArmed = await CallbackRescueReArm.TryReArmAsync(
            world.Rig.Store, (await world.Rig.GetAsync(holder))!, world.Rig.Time.GetUtcNow(), NullLogger.Instance, CancellationToken.None);
        reArmed.Should().BeTrue();
        await world.RunGraceAsync();

        using var scope = new AssertionScope();
        await world.AssertEscalatedNoNumberWithNoCallAsync(holder);
        var stuck = await world.Rig.Store.ListCallbackStuckAsync(world.Rig.Tenant, CancellationToken.None);
        stuck.Select(c => c.ConversationId).Should().Equal([holder], "the item returns to the supervisor's stuck view");
        (await world.Rig.GetAsync(holder))!.Metadata.Should().Contain(CallbackRescueKeys.CallbackAttempts, "0");
    }

    [RedFirstFact(ByHolder)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task EnterCsatStepAsync_ShouldStampNoCallbackNumber_WhenAHolderOfARescueCallHasNoSession()
    {
        using var world = new RescueCallWorld();

        var wrapped = await world.EnterCsatStepWithNoSessionAsync(NewRescueLinkedId());

        wrapped.Metadata.Should().NotContainKey("callbackNumber",
            "the holder's contact was resolved from the caller id the rescue leg announced");
    }

    [RedFirstFact(ByNumber)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task RescueDrop_ShouldDialTheRowsOwnNumber_WhenAnEarlierReplicaStampedTheCallerId()
    {
        using var world = new RescueCallWorld();
        await world.SeedAsync(ConversationState.WrapUp, RescueCallWorld.CustomerNumber, c =>
        {
            RescueRowOfTheEarlierImage(c);
            c.SetMetadata("rescueDialedNumber", RescueCallWorld.CustomerNumber);
            c.SetMetadata("callbackNumber", RescueCallWorld.OutboundNumber);
        });

        await world.RunGraceAsync();

        world.DialedChannels.Should().Equal([RescueCallWorld.ChannelTo(RescueCallWorld.CustomerNumber)],
            "a rescue row is dialed on its own number, whoever stamped the drop");
    }

    // ─── Controls: green before and after ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(AsteriskUniqueId)]
    [InlineData("rescue-1-1766700000.12")]   // a PBX whose systemname is "rescue-1"
    public async Task RescueDrop_ShouldPlaceTheCall_WhenAnOrdinaryInboundCallDropsAfterARescue(string linkedId)
    {
        using var world = new RescueCallWorld();
        var earlier = await world.SeedAsync(
            ConversationState.Resolved, RescueCallWorld.CustomerNumber, c => c.VoiceLinkedId = "1766600000.7", pending: false);
        await world.SeedAsync(ConversationState.Resolved, RescueCallWorld.CustomerNumber, c =>
        {
            RescueRowOfTheEarlierImage(c);
            c.SetMetadata(CallbackRescueRow.RescuedFromKey, earlier.Value);
        }, pending: false);
        await world.SeedAsync(ConversationState.WrapUp, RescueCallWorld.CustomerNumber, c =>
        {
            c.VoiceLinkedId = linkedId;
            c.SetMetadata("callbackNumber", RescueCallWorld.CustomerNumber);
        });

        await world.RunGraceAsync();

        world.DialedChannels.Should().Equal(RescueCallWorld.ChannelTo(RescueCallWorld.CustomerNumber));
    }

    [Fact]
    public async Task RescueDrop_ShouldPlaceTheCall_WhenARescueRowCarriesItsDialedNumber()
    {
        using var world = new RescueCallWorld();
        await world.SeedAsync(ConversationState.WrapUp, RescueCallWorld.CustomerNumber, c =>
        {
            RescueRowOfTheEarlierImage(c);
            c.SetMetadata("rescueDialedNumber", RescueCallWorld.CustomerNumber);
            c.SetMetadata("callbackNumber", RescueCallWorld.CustomerNumber);
        });

        await world.RunGraceAsync();

        world.DialedChannels.Should().Equal(RescueCallWorld.ChannelTo(RescueCallWorld.CustomerNumber));
    }

    [Fact]
    public async Task EnterCsatStepAsync_ShouldStampTheContactsNumber_WhenAnOrdinaryCallHasNoSession()
    {
        using var world = new RescueCallWorld();

        var wrapped = await world.EnterCsatStepWithNoSessionAsync(AsteriskUniqueId);

        wrapped.Metadata.Should().Contain("callbackNumber", RescueCallWorld.OutboundNumber,
            "an ordinary call with no session is called back on its contact's address");
    }

    // ─── A count of the same drop (design D5) ─────────────────────────────────────────────────────────────────────

    // Green at the unfixed HEAD, which never resets a count. Red on a take that resets every row (task 2.3 records it).
    [Fact]
    public async Task RescueDrop_ShouldKeepTheAttemptCount_WhenAnEarlierImageAlreadyCountedFailedCallsOfThisDrop()
    {
        using var world = new RescueCallWorld();
        world.Rig.AuthConfig.SeedVoiceCallbackMaxRetries(world.Rig.Tenant.Value, 2);
        var original = await world.SeedAsync(ConversationState.WrapUp, RescueCallWorld.CustomerNumber, c =>
        {
            c.VoiceLinkedId = AsteriskUniqueId;
            c.SetMetadata("callbackNumber", RescueCallWorld.CustomerNumber);
            c.SetMetadata(CallbackRescueKeys.CallbackAttempts, "2");
        });

        await world.RunGraceAsync();

        world.DialedChannels.Should().Equal(RescueCallWorld.ChannelTo(RescueCallWorld.CustomerNumber));
        (await world.AttemptOfLastDialAsync()).Should().Be("3", "the two calls already counted belong to this same drop");

        await world.Rig.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"));
        await world.Rig.RunAsync(TimeSpan.FromMinutes(10));

        world.Rig.Dials.Should().ContainSingle("the third failed call reaches the cap of 1 + 2 retries");
        world.Rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle().Which.Should().Contain("reason", "max_attempts");
        (await world.Rig.GetAsync(original))!.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true");
    }

    private static string NewRescueLinkedId() => RescueDialEntry.IdFor(EntityId.New());

    /// <summary>A rescue row as the image before this change saved it: no <c>rescueDialedNumber</c>.</summary>
    private static void RescueRowOfTheEarlierImage(Conversation row)
    {
        row.VoiceLinkedId = RescueDialEntry.IdFor(row.ConversationId);
        row.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
        row.SetMetadata(CallbackRescueRow.RescuedFromKey, EntityId.New().Value);
        row.SetMetadata(CallbackRescueKeys.CallbackAttempts, "1");
    }

    /// <summary>A second conversation the earlier image created for a rescue call, stamped with the leg's caller id.</summary>
    private static void StampedHolder(Conversation holder)
    {
        holder.VoiceLinkedId = NewRescueLinkedId();
        holder.SetMetadata("callbackNumber", RescueCallWorld.OutboundNumber);
    }
}

/// <summary>What the bridge did with one rescue call that dropped.</summary>
/// <param name="RescueId">The rescue conversation the call was dialed for.</param>
/// <param name="LinkedId">The call's linked id: the pre-assigned channel id of the rescue dial.</param>
/// <param name="LinkedAtQueueEntry">The conversations holding that linked id right after the queue entry.</param>
internal sealed record DroppedRescueCall(EntityId RescueId, string LinkedId, IReadOnlyList<string> LinkedAtQueueEntry);

/// <summary>
/// One tenant whose outbound caller id differs from the customer's number, with the voice bridge and the rescue worker over
/// the same store. The contact resolver and the bridge's contact store are one InMemory store, so a conversation created
/// from a leg's caller id lands on that number's contact.
/// </summary>
internal sealed class RescueCallWorld : IDisposable
{
    public const string OutboundNumber = "+5716000000";
    public const string CustomerNumber = "+5715550123";
    private const string QueueName = "q1";
    private const string SessionId = "s-rescue";
    private const string TrunkLeg = "PJSIP/t-1-00000001";
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);
    private readonly ICallSessionManager _sessions = Substitute.For<ICallSessionManager>();
    private readonly InMemoryContactStore _contacts = new();
    private readonly EntityId _agentId = EntityId.New();
    private readonly VoiceConversationBridge _bridge;

    public RescueCallWorld()
    {
        Rig = new RescueReplayRig(new ProbeConversationStore(new InMemoryConversationStore(), detached: true), outboundCallerId: OutboundNumber);
        Rig.Contacts.ResolveAsync(Arg.Any<TenantId>(), Arg.Any<ChannelAddress>(), Arg.Any<CancellationToken>())
            .Returns(call => ContactOfAsync(call.ArgAt<ChannelAddress>(1).Address));
        var queues = Substitute.For<IQueueStore>();
        queues.ListAsync(Rig.Tenant, Arg.Any<PagedQuery>(), Arg.Any<CancellationToken>()).Returns(new PagedResult<Queue>(
            [new Queue { QueueId = Rig.QueueId, TenantId = Rig.Tenant, Name = QueueName, CreatedAt = Rig.Time.GetUtcNow() }], 1, 1, 500));
        _bridge = Rig.CreateBridge(_sessions, contactStore: _contacts, queues: queues);
    }

    public RescueReplayRig Rig { get; }

    public IEnumerable<string?> DialedChannels => Rig.Dials.Select(d => d.Channel);

    private string AgentLeg => $"PJSIP/{Rig.Tenant.Value}-agent-{_agentId.Value}";

    public static string ChannelTo(string number) => $"PJSIP/t-1/sip:{number}@{RescueReplayRig.TrunkHost}";

    /// <summary>
    /// A voice conversation of the contact at <paramref name="contactNumber"/>, owned by the agent. Unless
    /// <paramref name="pending"/> is false it carries the facts of a drop that happened now: abnormal agent leg, the grace
    /// counted from now, an existing origin queue and no callback number.
    /// </summary>
    public async Task<EntityId> SeedAsync(
        ConversationState state, string contactNumber, Action<Conversation> shape, bool pending = true)
    {
        var now = Rig.Time.GetUtcNow();
        var conversation = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = Rig.Tenant,
            ContactId = (await ContactOfAsync(contactNumber)).ContactId,
            Channel = ChannelType.Voice,
            State = state,
            Owner = ConversationOwner.ForAgent(_agentId),
            CreatedAt = now,
            UpdatedAt = now,
        };
        if (pending)
            conversation.SetMetadata(CallbackRescueKeys.PendingCallbackEval, "true");
        if (state == ConversationState.WrapUp)
        {
            conversation.SetMetadata("agentLegAbnormal", "true");
            conversation.SetMetadata(CallbackRescueKeys.EvalSince, now.ToString("O", CultureInfo.InvariantCulture));
            conversation.SetMetadata("originQueueId", Rig.QueueId.Value);
        }

        shape(conversation);
        await Rig.Store.SaveAsync(conversation, CancellationToken.None);
        return conversation.ConversationId;
    }

    public Task RunGraceAsync() => Rig.RunAsync(Grace);

    /// <summary>
    /// The whole first rescue: an original drops, the worker dials the customer, the bridge sees that call start, enter the
    /// queue, reach an agent and end with the agent's leg lost, on a session whose caller leg announces
    /// <paramref name="callerIdNum"/>. The dial's answered outcome lands after the queue entry, so a row the bridge did not
    /// link is still unlinked there.
    /// </summary>
    public async Task<DroppedRescueCall> DialAndDropRescueCallAsync(string callerIdNum, bool callStartedReadMisses = false)
    {
        var original = await SeedAsync(ConversationState.WrapUp, CustomerNumber, c =>
        {
            c.VoiceLinkedId = "1766600000.7";
            c.SetMetadata("callbackNumber", CustomerNumber);
        });
        await RunGraceAsync();
        var dial = Rig.Dials.Should().ContainSingle("the first call goes out once the grace has passed").Subject;
        dial.Channel.Should().Be(ChannelTo(CustomerNumber));
        dial.CallerId.Should().Be(OutboundNumber);

        var linkedId = dial.ChannelId!;
        var rescueId = EntityId.From(linkedId[RescueDialEntry.IdPrefix.Length..]);
        Rig.Connection.GetVarValue = variable => variable switch
        {
            "TENANT_ID" => Rig.Tenant.Value,
            "VERBARA_OUTBOUND_ID" when !callStartedReadMisses => rescueId.Value,
            _ => null,
        };
        var session = SessionOf(linkedId, callerIdNum);
        await _bridge.HandleEventAsync(new CallStartedEvent(SessionId, RescueReplayRig.PrimaryNode, Rig.Time.GetUtcNow(), CallDirection.Inbound, null));
        await _bridge.HandleEventAsync(new CallQueuedEvent(SessionId, RescueReplayRig.PrimaryNode, Rig.Time.GetUtcNow(), session.QueueName!, 1));
        var linkedAtQueueEntry = await HoldersOfAsync(linkedId);

        await Rig.ReplayAsync(RescueCapture.Load("probe-answer.v1.json"));
        (await Rig.GetAsync(original))!.State.Should().Be(ConversationState.Resolved, "the customer answered the first rescue call");

        session.ConnectedAt = Rig.Time.GetUtcNow();
        await _bridge.HandleEventAsync(new CallConnectedEvent(
            SessionId, RescueReplayRig.PrimaryNode, Rig.Time.GetUtcNow(), null, session.QueueName, TimeSpan.FromSeconds(3)) { AgentInterface = AgentLeg });
        await Rig.RunAsync(TimeSpan.FromSeconds(30));
        await EndWithTheAgentLostAsync(session);
        return new DroppedRescueCall(rescueId, linkedId, linkedAtQueueEntry);
    }

    /// <summary>The call of a seeded <c>Active</c> conversation ends with the agent's leg lost.</summary>
    public async Task DropAsync(EntityId conversationId, string callerIdNum)
    {
        var session = SessionOf((await Rig.GetAsync(conversationId))!.VoiceLinkedId!, callerIdNum);
        session.TenantId = Rig.Tenant.Value;
        session.ConnectedAt = Rig.Time.GetUtcNow();
        await EndWithTheAgentLostAsync(session);
        (await Rig.GetAsync(conversationId))!.State.Should().Be(ConversationState.WrapUp, "the answered call dropped");
    }

    /// <summary>
    /// The survey step of an <c>Active</c> call whose session this pod does not hold; its contact's voice address is the
    /// outbound number. Returns the conversation as saved.
    /// </summary>
    public async Task<Conversation> EnterCsatStepWithNoSessionAsync(string linkedId)
    {
        _sessions.GetByLinkedId(linkedId).Returns((CallSession?)null);
        var id = await SeedAsync(ConversationState.Active, OutboundNumber, c => c.VoiceLinkedId = linkedId, pending: false);

        await _bridge.EnterCsatStepAsync(Rig.Tenant.Value, linkedId, TrunkLeg, CancellationToken.None);

        var wrapped = (await Rig.GetAsync(id))!;
        wrapped.State.Should().Be(ConversationState.WrapUp);
        wrapped.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true");
        return wrapped;
    }

    /// <summary>The ids of every conversation holding this linked id.</summary>
    public async Task<IReadOnlyList<string>> HoldersOfAsync(string linkedId)
    {
        var page = await Rig.Store.ListAsync(Rig.Tenant, new ConversationQuery { Page = 1, PageSize = 500 }, CancellationToken.None);
        return [.. page.Items.Where(c => c.VoiceLinkedId == linkedId).Select(c => c.ConversationId.Value)];
    }

    /// <summary>The attempt number the originator recorded on the rescue row of the last dial.</summary>
    public async Task<string?> AttemptOfLastDialAsync()
    {
        var rescueId = EntityId.From(Rig.Dials[^1].ChannelId![RescueDialEntry.IdPrefix.Length..]);
        return (await Rig.GetAsync(rescueId))?.Metadata.GetValueOrDefault(CallbackRescueKeys.CallbackAttempts);
    }

    public async Task AssertSecondDialReachesTheCustomerAsAttemptOneAsync()
    {
        var attempt = await AttemptOfLastDialAsync();
        using var scope = new AssertionScope();
        Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty("the dropped rescue call has a number to call back");
        DialedChannels.Skip(1).Should().Equal([ChannelTo(CustomerNumber)],
            "the customer is called back on the number the rescue dialed, not on the caller id its leg announced");
        attempt.Should().Be("1", "the drop of the rescue call is a new drop");
    }

    public async Task AssertEscalatedNoNumberWithNoCallAsync(EntityId conversationId)
    {
        var stored = (await Rig.GetAsync(conversationId))!;
        using var scope = new AssertionScope();
        DialedChannels.Should().BeEmpty("no number on the row is known to be the customer's");
        Rig.AuditsOf("conversation.callback.escalated").Select(a => a["reason"]).Should().Equal("no_number_or_queue");
        stored.State.Should().Be(ConversationState.WrapUp);
        stored.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true");
    }

    private async Task EndWithTheAgentLostAsync(CallSession session)
    {
        var now = Rig.Time.GetUtcNow();
        AddLeg(session, AgentLeg + "-00000002", ParticipantRole.Destination, null, HangupCause.NetworkOutOfOrder, now);
        await _bridge.HandleEventAsync(new CallEndedEvent(
            SessionId, RescueReplayRig.PrimaryNode, now, null, TimeSpan.FromSeconds(33), TimeSpan.FromSeconds(30)));
    }

    private CallSession SessionOf(string linkedId, string callerIdNum)
    {
        var session = RescueReplayRig.Session(SessionId, linkedId);
        session.QueueName = $"{Rig.Tenant.Value}-{QueueName}";
        AddLeg(session, TrunkLeg, ParticipantRole.Caller, callerIdNum);
        _sessions.GetById(SessionId).Returns(session);
        return session;
    }

    private async Task<Contact> ContactOfAsync(string number)
    {
        var address = new ChannelAddress(ChannelType.Voice, number);
        if (await _contacts.FindByAddressAsync(Rig.Tenant, address, CancellationToken.None) is { } known)
            return known;
        var contact = new Contact { ContactId = EntityId.New(), TenantId = Rig.Tenant, CreatedAt = Rig.Time.GetUtcNow() };
        contact.AddAddress(address);
        await _contacts.SaveAsync(contact, CancellationToken.None);
        return contact;
    }

    // CallSession.AddParticipant is Sdk-internal, so a leg can only be attached by reflection (as VoiceConversationBridgeTests).
    private static void AddLeg(
        CallSession session, string channel, ParticipantRole role, string? callerIdNum, HangupCause? cause = null, DateTimeOffset? leftAt = null)
    {
        var add = typeof(CallSession).GetMethod("AddParticipant", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CallSession.AddParticipant not found.");
        add.Invoke(session, [new SessionParticipant
        {
            UniqueId = channel,
            Channel = channel,
            Technology = "PJSIP",
            Role = role,
            CallerIdNum = callerIdNum,
            HangupCause = cause,
            LeftAt = leftAt,
            JoinedAt = DateTimeOffset.UnixEpoch,
        }]);
    }

    public void Dispose()
    {
        _bridge.Dispose();
        Rig.Dispose();
    }
}
