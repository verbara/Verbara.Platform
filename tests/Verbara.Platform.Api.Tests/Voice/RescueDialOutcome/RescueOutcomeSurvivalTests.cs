using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.InMemory;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Ami.Responses;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 1.2, groups "outcome path", "link before resolve" and "liveness" (design D4, D6): an
/// observed dial outcome survives a store that throws, an answered call is linked before its original is resolved, and the
/// deadline asks Asterisk whether the dialed leg is up. The real worker, originator, observer, applier and call liveness
/// run over <see cref="RescueReplayRig"/>; the store double (<see cref="ProbeConversationStore"/>) throws a transient
/// <see cref="NpgsqlException"/> where a test says so, the AMI double answers the <c>GetVar</c>, and the outcomes are the
/// lab's captured frames.
/// </summary>
public sealed class RescueOutcomeSurvivalTests
{
    private const string ByOutcome = "task 2.2 keeps an observed outcome until its transition returned";
    private const string ByLink = "tasks 2.2 and 2.4 link the row before they resolve the original";
    private const string ByLiveness = "task 2.4 asks Asterisk at the deadline";

    // ─── Outcome path (design D4) ─────────────────────────────────────────────────────────────────────────────────

    [RedFirstFact(ByOutcome)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Outcome_ShouldScheduleTheSecondCall_WhenTheFirstWriteOfABusyOutcomeThrows()
    {
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueStep = Blips(1);

        await call.ReplayBusyAsync();
        await call.Rig.RunAsync(TimeSpan.FromSeconds(100));   // past the deadline, and past the 1 min before call 2

        call.Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty("one failed write must not lose a busy outcome");
        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle()
            .Which.Should().Contain("outcome_class", "busy").And.Contain("attempt", "1");
        call.Rig.Dials.Should().HaveCount(2, "a busy line is called a second time");
        (await call.RowAsync()).Should().BeNull("the busy call's row is removed once its outcome is written");
    }

    [RedFirstFact(ByOutcome)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldApplyTheObservedBusy_WhenEveryWriteOfItFailedUntilTheDeadline()
    {
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueStep = () =>
        {
            if (call.Rig.Time.GetUtcNow() < call.Entry.Deadline)
                throw Blip();
        };

        await call.ReplayBusyAsync();
        await call.RunToFirstSweepAfterTheDeadlineAsync();

        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle()
            .Which.Should().Contain("outcome_class", "busy", "the deadline applies the outcome this replica observed");
        call.Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty();
        await call.Rig.RunAsync(TimeSpan.FromSeconds(65));
        call.Rig.Dials.Should().HaveCount(2, "a busy line is called a second time");
    }

    [RedFirstFact(ByOutcome)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task ApplyOutcomeAsync_ShouldKeepTheRescueRow_WhenTheTransitionThrew()
    {
        var store = new ProbeConversationStore(new InMemoryConversationStore(), detached: true);
        using var rig = new OutcomeApplierRig(store);
        var entry = await rig.SeedAttemptAsync();
        store.BeforeRescueStep = Blips(1);

        try
        {
            await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Busy, cause: 17), CancellationToken.None);
        }
        catch (NpgsqlException)
        {
            // Whether the applier reports "not returned" or lets the blip out is the fix's choice; the row is the subject.
        }

        (await rig.RowAsync(entry)).Should().NotBeNull("the attempt is still undecided, so its row stays");
        await rig.PassRowSettleAsync();
        (await rig.RowAsync(entry)).Should().NotBeNull("no removal repeat was scheduled either");
        (await rig.OriginalAsync(entry))!.Metadata.Should().Contain(CallbackRescueKeys.DialActionId, entry.ActionId);
        rig.AuditActions().Should().BeEmpty();
    }

    [RedFirstFact(ByOutcome)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Outcome_ShouldResolveTheOriginalOnce_WhenTheFirstWriteOfAnAnsweredOutcomeThrows()
    {
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueStep = Blips(1);

        await call.ReplayAnswerAsync();
        await call.Rig.RunAsync(TimeSpan.FromSeconds(20));

        await call.AssertAnsweredOnceAsync("a re-delivery applies the answer whose first write threw");
        (await call.Store.TryLinkRescueRowAsync(call.Rig.Tenant, call.Entry.RescueId, call.Entry.ChannelId, CancellationToken.None))
            .Should().BeFalse("a linked row is never linked again");
    }

    // ─── Link before resolve (design D6) ──────────────────────────────────────────────────────────────────────────

    [RedFirstFact(ByLink)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Outcome_ShouldNotResolveTheOriginal_WhenTheLinkOfAnAnsweredOutcomeThrowsOnce()
    {
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueLink = Blips(1);

        await call.ReplayAnswerAsync();

        await call.AssertStillInFlightAsync("the link threw, so nothing resolves the original in this pass");
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeTrue("the decided outcome is kept until it is applied");

        await call.Rig.RunAsync(TimeSpan.FromSeconds(20));    // no new AMI event: only a re-delivery can apply it

        await call.AssertAnsweredOnceAsync("the re-delivery links the row and then resolves the original");
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse("an applied outcome is forgotten");
    }

    [RedFirstFact(ByLink)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldNotResolveTheOriginal_WhenTheLinkOfAnUpUnlinkedRowThrowsOnce()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = Blips(1);

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.AssertStillInFlightAsync("the first sweep finds the leg up and cannot link its row");

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        await call.AssertAnsweredOnceAsync("the next sweep links the row and then resolves the original");
    }

    [RedFirstFact(ByLink)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldEscalateNoOutcomeAndKeepTheRow_WhenTheLinkFailsPastTheStaleBound()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = static () => throw Blip();

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.AssertStillInFlightAsync("the leg is up and its row could not be linked");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        await call.AssertStillInFlightAsync("the link is retried on every sweep until the stale bound");

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);
        await call.PassRowSettleAsync();

        (await call.AssertEscalatedOnceAsync()).Should().Contain("rescue_conversation", call.Entry.RescueId.Value,
            "the supervisor's item names the row to check");
        await call.AssertRowKeptUnlinkedAsync();
    }

    [RedFirstFact(ByLink)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldEscalateNoOutcomeAndRemoveTheRow_WhenTheLinkFailsAndTheLegEndedBeforeTheStaleBound()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = static () => throw Blip();

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.AssertStillInFlightAsync("the leg is up and its row could not be linked");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        call.LegEnded();

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        (await call.AssertEscalatedOnceAsync()).Should().NotContainKey("rescue_conversation", "no row is kept")
            .And.NotContainKey("observed_outcome", "no outcome was observed");
        (await call.RowAsync()).Should().BeNull("the call is over, so no agent can take its row");
    }

    [RedFirstFact(ByLink)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldEscalateNoOutcomeAndKeepTheRow_WhenAnObservedAnswerKeepsFailingToLinkPastTheStaleBound()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = static () => throw Blip();

        await call.ReplayAnswerAsync();
        await call.AssertStillInFlightAsync("an answered call whose row is not linked resolves nothing");
        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        await call.AssertStillInFlightAsync("neither a re-delivery nor a sweep could link the row");

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);
        await call.PassRowSettleAsync();

        (await call.AssertEscalatedOnceAsync()).Should().Contain("rescue_conversation", call.Entry.RescueId.Value);
        await call.AssertRowKeptUnlinkedAsync();
        await call.AssertSettledForGoodAsync();
    }

    [RedFirstFact(ByLink)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldEscalateNoOutcomeNameTheObservedAnswerAndRemoveTheRow_WhenAnObservedAnswersLegEndedBeforeTheStaleBound()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = static () => throw Blip();

        await call.ReplayAnswerAsync();
        await call.AssertStillInFlightAsync("an answered call whose row is not linked resolves nothing");
        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        call.LegEnded();

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        (await call.AssertEscalatedOnceAsync()).Should().Contain("observed_outcome", "answered",
                "the supervisor learns that the customer answered and hung up unserved")
            .And.NotContainKey("rescue_conversation", "no row is kept");
        (await call.RowAsync()).Should().BeNull("the call is over, so no agent can take its row");
        await call.AssertSettledForGoodAsync();
    }

    // ─── Liveness (design D6) ─────────────────────────────────────────────────────────────────────────────────────

    [RedFirstFact(ByLiveness)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldResolveAnswered_WhenAsteriskReportsTheDialedLegUpAndThisPodHasNoSession()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();
        call.LegIs("Up");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.AssertAnsweredOnceAsync("Asterisk reports the customer on the line, whichever pod holds the session");
        call.AssertAskedAsteriskAboutTheDialedLeg();
    }

    [RedFirstFact(ByLiveness)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldLinkTheRowAndResolveAnswered_WhenTheRowIsUnlinkedAndAsteriskReportsTheLegUp()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.AssertAnsweredOnceAsync("the customer waits in the queue on a row the lost outcome never linked");
        call.AssertAskedAsteriskAboutTheDialedLeg();
    }

    [RedFirstFact(ByLiveness)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldEscalateNoOutcome_WhenAsteriskReportsNoSuchChannelAndThisPodHoldsANotEndedSession()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();
        call.HoldLiveSession();                               // stale: the AMI gap that lost the outcome lost the hangup too
        call.LegEnded();

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        (await call.OriginalAsync()).State.Should().Be(ConversationState.WrapUp, "a customer who was never reached is not answered");
        await call.AssertEscalatedOnceAsync();
        call.AssertAskedAsteriskAboutTheDialedLeg();
    }

    // The phase-0 run (cell 0.2) named the case: Success with an empty Value says nothing about the leg, so the query failed
    // and the pod-local session decides. The pair pins both sides: a session is read, and the empty answer is not "up".

    [RedFirstFact(ByLiveness)]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Deadline_ShouldReadThePodLocalSession_WhenAsteriskAnswersSuccessWithAnEmptyState()
    {
        using var call = await DialedRescue.CreateAsync();
        call.HoldLiveSession();                               // the row is unlinked: the session is found by the channel id
        call.LegIs("");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.AssertAnsweredOnceAsync("the query failed, and this pod holds the call's live session");
        call.AssertAskedAsteriskAboutTheDialedLeg();
    }

    [Fact] // green before and after: no query is made at the unfixed HEAD; it goes red on a fix that reads Success as "up"
    public async Task Deadline_ShouldEscalateNoOutcome_WhenAsteriskAnswersSuccessWithAnEmptyStateAndThisPodHasNoSession()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();
        call.LegIs("");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.AssertEscalatedOnceAsync();
        call.Rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty("an empty state is not a leg that is up");
    }

    internal static NpgsqlException Blip() => new("the store is unreachable", new TimeoutException("a transient store blip"));

    /// <summary>A hook whose first <paramref name="count"/> calls throw a transient store error.</summary>
    private static Action Blips(int count)
    {
        var left = count;
        return () =>
        {
            if (Interlocked.Decrement(ref left) >= 0)
                throw Blip();
        };
    }
}

/// <summary>
/// The held-elsewhere case of link before resolve (design D6, note of audit r2), over Postgres, whose link statement is
/// the one that refuses a call another conversation of the tenant already holds.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RescueCallHeldElsewherePostgresTests(RescuePostgresFixture db) : IClassFixture<RescuePostgresFixture>
{
    [RedFirstFact("task 2.2 removes the orphan row of a call another conversation holds")]
    [Trait("RedFirst", RedFirstFactAttribute.Change)]
    public async Task Outcome_ShouldResolveAndRemoveTheOrphanRow_WhenAnotherConversationAlreadyHoldsTheCall()
    {
        using var call = await DialedRescue.CreateAsync(db.StoreFor(await db.CreateDatabaseAsync()));
        // OnCallQueued creates this one when the CallStarted GetVar of VERBARA_OUTBOUND_ID missed.
        var holder = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = call.Rig.Tenant,
            ContactId = EntityId.New(),
            Channel = ChannelType.Voice,
            State = ConversationState.Queued,
            VoiceLinkedId = call.Entry.ChannelId,
            CreatedAt = call.Rig.Time.GetUtcNow(),
            UpdatedAt = call.Rig.Time.GetUtcNow(),
        };
        await call.Store.SaveAsync(holder, CancellationToken.None);
        call.LegIs("Up");

        await call.ReplayAnswerAsync();
        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        (await call.OriginalAsync()).State.Should().Be(ConversationState.Resolved);
        call.Rig.AuditsOf("conversation.callback.enqueued").Should().ContainSingle();
        call.Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty();
        (await call.RowAsync()).Should().BeNull("the holder tracks the call, so the unlinked rescue row is an orphan");
        var all = await call.Store.ListAsync(call.Rig.Tenant, new ConversationQuery { Page = 1, PageSize = 50 }, CancellationToken.None);
        all.Items.Where(c => c.VoiceLinkedId == call.Entry.ChannelId).Should().ContainSingle()
            .Which.ConversationId.Should().Be(holder.ConversationId);
    }
}

/// <summary>
/// One dropped original whose first rescue call has just been accepted by Asterisk, with no outcome yet: the rescue row is
/// <c>Queued</c> and unlinked, this pod holds no session of the call, and Asterisk knows no such channel until a test
/// says otherwise. The dial leaves at a sweep, so the first sweep past its 62 s deadline runs at 65 s, the last one
/// inside the stale bound (deadline + 60 s) at 120 s and the first past it at 125 s.
/// </summary>
internal sealed class DialedRescue : IDisposable
{
    private const int RowLinkedEventId = 9192;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);
    private readonly ICallSessionManager _sessions = Substitute.For<ICallSessionManager>();
    private readonly LogRecordCapture _logs = new();
    private readonly LoggerFactory _loggers;
    private EntityId _originalId = EntityId.New();
    private RescueDialEntry? _entry;
    private bool _linkedByTheBridge;

    private DialedRescue(IConversationStore inner)
    {
        Store = new ProbeConversationStore(inner, detached: true);
        _loggers = new LoggerFactory([_logs]);
        Rig = new RescueReplayRig(
            Store, callSessions: _sessions, applierLogger: _loggers.CreateLogger<CallbackRescueOutcomeApplier>());
    }

    public RescueReplayRig Rig { get; }

    public ProbeConversationStore Store { get; }

    public RescueDialEntry Entry => _entry ?? throw new InvalidOperationException("no dial was sent");

    public static async Task<DialedRescue> CreateAsync(IConversationStore? inner = null)
    {
        var call = new DialedRescue(inner ?? new InMemoryConversationStore());
        call._originalId = await call.Rig.SeedDroppedOriginalAsync();
        await call.Rig.RunAsync(Grace);
        call.Rig.Dials.Should().ContainSingle("the first call goes out once the grace has passed");
        call._entry = RescueDialEntry.FromRecord(call.Rig.Tenant, call._originalId, (await call.OriginalAsync()).Metadata);
        (await call.RowAsync())!.VoiceLinkedId.Should().BeNull();
        return call;
    }

    public async Task<Conversation> OriginalAsync() => (await Rig.GetAsync(_originalId))!;

    public Task<Conversation?> RowAsync() => Rig.GetAsync(Entry.RescueId);

    public Task ReplayBusyAsync() => Rig.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"), dial: 0);

    public Task ReplayAnswerAsync() => Rig.ReplayAsync(RescueCapture.Load("probe-answer.v1.json"), dial: 0);

    /// <summary>Asterisk answers <c>CHANNEL(state)</c> of the dialed leg with Success and this value.</summary>
    public void LegIs(string state) => Rig.Connection.OnGetVar = asked =>
        asked.Channel == Entry.ChannelId && asked.Variable == "CHANNEL(state)"
            ? new GetVarResponse { Response = "Success", Variable = asked.Variable, Value = state }
            : null;

    /// <summary>Asterisk knows no channel by the dialed leg's id (the replay connection's default answer).</summary>
    public void LegEnded() => Rig.Connection.OnGetVar = null;

    /// <summary>This pod holds a session of the call that has not ended.</summary>
    public void HoldLiveSession()
    {
        var session = RescueReplayRig.Session("s-rescue", Entry.ChannelId);
        _sessions.GetByLinkedId(Entry.ChannelId).Returns(session);
    }

    /// <summary>The bridge's <c>CallStarted</c> link landed before the outcome was lost.</summary>
    public async Task LinkRowAsync()
    {
        (await Store.TryLinkRescueRowAsync(Rig.Tenant, Entry.RescueId, Entry.ChannelId, CancellationToken.None)).Should().BeTrue();
        _linkedByTheBridge = true;
    }

    public Task RunToFirstSweepAfterTheDeadlineAsync() => RunToAsync(Entry.StartedAt + TimeSpan.FromSeconds(65));

    public Task RunToLastSweepBeforeTheStaleBoundAsync() => RunToAsync(Entry.StartedAt + TimeSpan.FromSeconds(120));

    public Task PassRowSettleAsync() => Rig.RunAsync(Rig.Rescue.RowSettle);

    private Task RunToAsync(DateTimeOffset instant) => Rig.RunAsync(instant - Rig.Time.GetUtcNow());

    /// <summary>The original is pending with this attempt's record, nothing is audited, and the row still waits unlinked.</summary>
    public async Task AssertStillInFlightAsync(string because)
    {
        var original = await OriginalAsync();
        original.State.Should().Be(ConversationState.WrapUp, because);
        Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty(because);
        original.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true", because)
            .And.Contain(CallbackRescueKeys.DialActionId, Entry.ActionId, because)
            .And.ContainKey(CallbackRescueKeys.DialState, because)
            .And.NotContainKey(CallbackRescueKeys.CallbackStuck, because);
        Rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty(because);
        Rig.AuditsOf("conversation.callback.failed").Should().BeEmpty(because);
        await AssertRowKeptUnlinkedAsync();
    }

    /// <summary>The original resolved with one <c>enqueued</c>; the row linked once to the dialed leg and still queued.</summary>
    public async Task AssertAnsweredOnceAsync(string because)
    {
        (await OriginalAsync()).State.Should().Be(ConversationState.Resolved, because);
        Rig.AuditsOf("conversation.callback.enqueued").Should().ContainSingle(because);
        Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty(because);
        var row = await RowAsync();
        row.Should().NotBeNull("the customer waits in the queue");
        row!.State.Should().Be(ConversationState.Queued);
        row.VoiceLinkedId.Should().Be(Entry.ChannelId);
        Store.RescueLinks.Should().Be(1, "the row is linked once");
        _logs.Records.Count(r => r.EventId.Id == RowLinkedEventId).Should().Be(_linkedByTheBridge ? 0 : 1, "one 9192 for a link the outcome wrote");
    }

    /// <summary>One <c>escalated</c> with reason <c>no_outcome</c>, the original stuck and never resolved; returns that audit.</summary>
    public async Task<IReadOnlyDictionary<string, string>> AssertEscalatedOnceAsync()
    {
        var audit = Rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle().Subject;
        audit.Should().Contain("reason", "no_outcome");
        var original = await OriginalAsync();
        original.State.Should().Be(ConversationState.WrapUp);
        original.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true");
        Rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty();
        return audit;
    }

    public async Task AssertRowKeptUnlinkedAsync()
    {
        var row = await RowAsync();
        row.Should().NotBeNull("the rescue row is kept");
        row!.State.Should().Be(ConversationState.Queued);
        row.VoiceLinkedId.Should().BeNull();
    }

    /// <summary>The routing entry is gone, and two more sweeps audit nothing and dial nothing.</summary>
    public async Task AssertSettledForGoodAsync()
    {
        Rig.Observer.IsTracking(Entry.ActionId).Should().BeFalse("the escalation returned, so the entry is forgotten");
        var audits = Rig.Audit.ReceivedCalls().Count();
        await Rig.RunAsync(2 * RescueReplayRig.SweepInterval);
        Rig.Audit.ReceivedCalls().Should().HaveCount(audits, "a settled attempt is applied once");
        Rig.Dials.Should().ContainSingle();
        await AssertEscalatedOnceAsync();
    }

    public void AssertAskedAsteriskAboutTheDialedLeg() =>
        Rig.Connection.GetVars.Should().Contain(a => a.Channel == Entry.ChannelId && a.Variable == "CHANNEL(state)",
            "the query carries the pre-assigned channel id");

    public void Dispose()
    {
        Rig.Dispose();
        _loggers.Dispose();
        _logs.Dispose();
    }
}
