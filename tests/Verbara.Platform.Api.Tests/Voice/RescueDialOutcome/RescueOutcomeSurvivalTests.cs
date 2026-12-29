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
using Verbara.Sdk.Sessions;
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
    /// <summary>The default queue wait limit, and one sweep more.</summary>
    private static readonly TimeSpan s_queueTimeout =
        TimeSpan.FromSeconds(new DistributionOptions().DefaultQueueTimeoutSeconds) + RescueReplayRig.SweepInterval;

    // ─── Outcome path (design D4) ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task Outcome_ShouldKeepTheRowUntilTheWriteAndRemoveItWithinRowSettle_WhenABusyWriteThrowsTwiceThenSucceeds()
    {
        // Spec outbound-trunk-dialing "A failed dial whose outcome cannot be recorded yet keeps its rescue conversation".
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueStep = Blips(2);

        await call.ReplayBusyAsync();
        (await call.RowAsync()).Should().NotBeNull("the first write threw");
        await call.Rig.RunAsync(TimeSpan.FromSeconds(3));     // the re-delivery at 1 s threw too; the next one is due at 4 s
        (await call.RowAsync()).Should().NotBeNull("the busy outcome is not recorded yet");
        call.Rig.AuditsOf("conversation.callback.failed").Should().BeEmpty();

        await call.Rig.RunAsync(TimeSpan.FromSeconds(1));
        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "busy");
        await call.PassRowSettleAsync();

        (await call.RowAsync()).Should().BeNull("the row goes once the outcome is recorded");
        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle("the attempt counts as failed once");
    }

    [Fact]
    public async Task Outcome_ShouldAuditOnce_WhenARedeliveryLosesToTheDeadlinesApplicationOfTheSameOutcome()
    {
        // The re-delivery at 14 s falls on the sweep at 65 s, the first one past the deadline. It has read the original and is
        // about to write when that sweep runs.
        using var call = await DialedRescue.CreateAsync();
        var last = call.Entry.StartedAt + TimeSpan.FromSeconds(65);
        await call.Rig.RunAsync(TimeSpan.FromSeconds(51));
        var sweptInside = 0;
        call.Store.BeforeRescueStep = () =>
        {
            if (call.Rig.Time.GetUtcNow() < last)
                throw Blip();
            if (Interlocked.Exchange(ref sweptInside, 1) == 0)
                call.Rig.Worker.SweepOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        };

        await call.ReplayBusyAsync();
        await call.Rig.RunAsync(TimeSpan.FromSeconds(14));

        sweptInside.Should().Be(1);
        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "busy");
        call.Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty();
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse();
        (await call.RowAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Deadline_ShouldEscalateNoOutcome_WhenTheUnappliedOutcomeWasPruned()
    {
        using var call = await DialedRescue.CreateAsync();
        var recovered = false;
        call.Store.BeforeRescueStep = () =>
        {
            if (!recovered)
                throw Blip();
        };
        await call.ReplayBusyAsync();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        call.Rig.Time.Advance(TimeSpan.FromSeconds(4));       // past the stale bound, before the next sweep
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeTrue("nothing registered a dial since");
        call.Rig.Observer.Register(AnotherDial(call)).Should().BeTrue();
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse("a registration drops every entry past the bound");
        recovered = true;

        await call.Rig.RunAsync(TimeSpan.FromSeconds(1));

        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
        await call.AssertEscalatedOnceAsync();
        call.Rig.Dials.Should().ContainSingle();
    }

    [Fact]
    public async Task Outcome_ShouldNotBeRedelivered_WhenPublishingTheWonTransitionThrows()
    {
        using var call = await DialedRescue.CreateAsync();
        var published = 0;
        using var subscription = call.Rig.EventBus.Events.Subscribe(e =>
        {
            if (e is not ConversationStateChangedEvent)
                return;
            published++;
            throw new InvalidOperationException("a subscriber failed");
        });

        await call.ReplayAnswerAsync();

        published.Should().Be(1);
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse("the transition returned, so nothing is left to deliver");
        await call.AssertAnsweredOnceAsync("the publish failed after the transition won");
        await call.Rig.RunAsync(TimeSpan.FromSeconds(70));
        published.Should().Be(1);
        await call.AssertAnsweredOnceAsync("nothing is applied again");
    }

    // Verify P3-4, accepted (design, Risks): a write that committed before its call threw keeps the right outcome and loses its
    // audit, because an audit is written at most once, after a transition that returned.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Outcome_ShouldKeepTheDecisionAndWriteNoAudit_WhenItsWriteCommitsAndThenThrows(bool answered)
    {
        using var call = await DialedRescue.CreateAsync();
        call.Store.AfterRescueStep = Blips(1);

        await (answered ? call.ReplayAnswerAsync() : call.ReplayBusyAsync());
        var decided = await call.OriginalAsync();
        await call.Rig.RunAsync(TimeSpan.FromSeconds(20));    // the re-delivery finds the step already done

        decided.Metadata.Should().NotContainKeys(CallbackRescueKeys.DialRecord);
        if (answered)
            decided.State.Should().Be(ConversationState.Resolved);
        else
            decided.Metadata.Should().ContainKey(CallbackRescueKeys.NextAttemptAt).And.NotContainKey(CallbackRescueKeys.CallbackStuck);
        (await call.OriginalAsync()).Should().BeEquivalentTo(decided, "no second transition changed the original");
        call.Rig.Audit.ReceivedCalls().Should().BeEmpty("the transition that decided the attempt never returned");
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse("the re-delivery's transition returned, lost");
    }

    // Audit round 7, P2: past the re-deliveries only the pending sweep applied a held outcome, and that sweep does not list
    // an original a human closed.

    [Theory]
    [InlineData(ConversationState.Closed, false)]
    [InlineData(ConversationState.Closed, true)]
    [InlineData(ConversationState.Resolved, false)]
    public async Task Sweep_ShouldRemoveTheFailedRow_WhenTheOriginalLeftWrapUpAfterEveryRedeliveryFailed(
        ConversationState leftTo, bool rowAbandoned)
    {
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueStep = static () => throw Blip();
        await call.ReplayBusyAsync();
        await call.Rig.RunAsync(TimeSpan.FromSeconds(16));    // the re-deliveries at 1, 4 and 14 s threw as well
        if (rowAbandoned)
        {
            await call.LinkRowAsync();                        // the bridge tracked the failed leg and saved its end
            var ended = (await call.RowAsync())!;
            ended.TransitionTo(ConversationState.Abandoned, call.Rig.Time.GetUtcNow());
            await call.Store.SaveAsync(ended, CancellationToken.None);
        }

        var original = await call.OriginalAsync();
        original.TransitionTo(leftTo, call.Rig.Time.GetUtcNow());
        await call.Store.SaveAsync(original, CancellationToken.None);
        var left = await call.OriginalAsync();
        call.Store.BeforeRescueStep = null;

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.PassRowSettleAsync();

        (await call.RowAsync()).Should().BeNull("a failed dial leaves no conversation, whoever settled its original");
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse("nothing is left to apply");
        (await call.OriginalAsync()).Should().BeEquivalentTo(left, "the person's decision stands");
        call.Rig.Audit.ReceivedCalls().Should().BeEmpty();
        call.Rig.Dials.Should().ContainSingle();
    }

    [Fact]
    public async Task Sweep_ShouldKeepTheRow_WhenAnAnsweredOutcomeIsHeldAndTheOriginalWasClosed()
    {
        // Only an observed failure proves that nobody is on the line.
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueStep = static () => throw Blip();
        await call.ReplayAnswerAsync();
        var original = await call.OriginalAsync();
        original.TransitionTo(ConversationState.Closed, call.Rig.Time.GetUtcNow());
        await call.Store.SaveAsync(original, CancellationToken.None);

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        (await call.RowAsync())!.State.Should().Be(ConversationState.Queued, "the customer who answered waits in the queue");
    }

    // ─── Link before resolve (design D6) ──────────────────────────────────────────────────────────────────────────

    [Fact]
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

    [Fact]
    public async Task Deadline_ShouldNotResolveTheOriginal_WhenTheLinkOfAnUpUnlinkedRowThrowsOnce()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = Blips(1);

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.AssertStillInFlightAsync("the first sweep finds the leg up and cannot link its row");
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeTrue("an outcome that still arrives can decide the attempt");

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        await call.AssertAnsweredOnceAsync("the next sweep links the row and then resolves the original");
    }

    [Fact]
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

    [Fact]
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

    [Fact]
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

        (await call.AssertEscalatedOnceAsync()).Should().Contain("rescue_conversation", call.Entry.RescueId.Value)
            .And.NotContainKey("observed_outcome", "the audit carries one of the two fields, never both");
        await call.AssertRowKeptUnlinkedAsync();
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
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

    [Fact]
    public async Task Outcome_ShouldResolveWithNoSecondLink_WhenTheBridgeAlreadyLinkedTheRow()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();

        await call.ReplayAnswerAsync();

        await call.AssertAnsweredOnceAsync("the bridge's link is a link of the call");
        call.LogsOf(DialedRescue.RowLinkFailedEventId).Should().BeEmpty("a refused write on a linked row is not a failure");
    }

    [Fact]
    public async Task Outcome_ShouldNotResolveTheOriginal_WhenTheRowIsGoneAndNobodyHoldsTheCall()
    {
        using var call = await DialedRescue.CreateAsync();
        (await call.Store.TryRemoveRescueRowAsync(
            call.Rig.Tenant, call.Entry.RescueId, [ConversationState.Queued], requireUnlinked: true, CancellationToken.None)).Should().BeTrue();

        await call.ReplayAnswerAsync();

        var original = await call.OriginalAsync();
        original.State.Should().Be(ConversationState.WrapUp);
        original.Metadata.Should().Contain(CallbackRescueKeys.DialActionId, call.Entry.ActionId, "no transition ran");
        call.Rig.Audit.ReceivedCalls().Should().BeEmpty();
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse("another processor settled the attempt");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.AssertEscalatedOnceAsync();                // the attempt was still in flight after all: today's rule
        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
    }

    [Fact]
    public async Task Deadline_ShouldKeepTheExpiredEntryAndNameTheObservedAnswer_WhenTheEscalationThrowsOnce()
    {
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueLink = static () => throw Blip();
        await call.ReplayAnswerAsync();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        await call.AssertStillInFlightAsync("no link write succeeded");
        call.LegEnded();
        call.Store.BeforeRescueStep = Blips(1);

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        await call.AssertStillInFlightAsync("the escalation threw");
        call.Rig.Observer.TryGetDecided(call.Entry.ActionId, call.Rig.Time.GetUtcNow())
            .Should().NotBeNull("the escalation did not return").And.Match<RescueDecidedOutcome>(d => d.Expired);

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        (await call.AssertEscalatedOnceAsync()).Should().Contain("observed_outcome", "answered");
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Deadline_ShouldOmitTheObservedOutcome_WhenAnotherDialWasRegisteredAfterTheBound()
    {
        using var call = await DialedRescue.CreateAsync();
        call.Store.BeforeRescueLink = static () => throw Blip();
        await call.ReplayAnswerAsync();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        call.LegEnded();
        call.Rig.Time.Advance(TimeSpan.FromSeconds(4));       // past the stale bound, before the next sweep
        call.Rig.Observer.Register(AnotherDial(call)).Should().BeTrue();

        await call.Rig.RunAsync(TimeSpan.FromSeconds(1));

        (await call.AssertEscalatedOnceAsync()).Should().NotContainKey("observed_outcome", "the registration dropped the expired entry");
        (await call.RowAsync()).Should().BeNull();
    }

    // ─── Liveness (design D6) ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deadline_ShouldResolveAnswered_WhenAsteriskReportsTheDialedLegUpAndThisPodHasNoSession()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();
        call.LegIs("Up");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.AssertAnsweredOnceAsync("Asterisk reports the customer on the line, whichever pod holds the session");
        call.AssertAskedAsteriskAboutTheDialedLeg();
    }

    [Fact]
    public async Task Deadline_ShouldLinkTheRowAndResolveAnswered_WhenTheRowIsUnlinkedAndAsteriskReportsTheLegUp()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.AssertAnsweredOnceAsync("the customer waits in the queue on a row the lost outcome never linked");
        call.AssertAskedAsteriskAboutTheDialedLeg();
    }

    [Fact]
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
    // and the pod-local session says only whether the call ended. A session that has not ended never proves an answer.

    [Fact]
    public async Task Deadline_ShouldStayUndecidedUntilAsteriskSaysUp_WhenTheQueryFailsAndThisPodsSessionIsQueued()
    {
        using var call = await DialedRescue.CreateAsync();
        call.HoldLiveSession();                               // Queued; the row is unlinked: found by the channel id
        call.LegIs("");

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.AssertStillInFlightAsync("a queued session does not prove an answer");
        call.AssertAskedAsteriskAboutTheDialedLeg();

        call.LegIs("Up");
        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        await call.AssertAnsweredOnceAsync("the next sweep asked again and Asterisk said Up");
    }

    [Fact]
    public async Task Deadline_ShouldResolveAnswered_WhenTheQueryFailsAndAnAgentTakesTheRowOfAQueuedSession()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();
        call.HoldLiveSession();
        call.LegIs("");
        await call.RunToFirstSweepAfterTheDeadlineAsync();
        (await call.OriginalAsync()).Metadata.Should().Contain(CallbackRescueKeys.DialActionId, call.Entry.ActionId, "a queued session does not prove an answer");

        var row = (await call.RowAsync())!;
        row.TransitionTo(ConversationState.Offered, call.Rig.Time.GetUtcNow());
        row.TransitionTo(ConversationState.Active, call.Rig.Time.GetUtcNow());
        row.Owner = ConversationOwner.ForAgent(EntityId.New());
        await call.Store.SaveAsync(row, CancellationToken.None);
        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        (await call.OriginalAsync()).State.Should().Be(ConversationState.Resolved);
        call.Rig.AuditsOf("conversation.callback.enqueued").Should().ContainSingle();
        call.Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty();
    }

    [Fact]
    public async Task Deadline_ShouldEscalateAndKeepTheRow_WhenAnObservedAnswerExpiredAndTheQueryFailsWithAQueuedSession()
    {
        // Accepted limit (design, Risks): the link would succeed again, but nothing in this sweep proves the leg is up.
        using var call = await DialedRescue.CreateAsync();
        call.HoldLiveSession();
        call.Store.BeforeRescueLink = static () => throw Blip();
        await call.ReplayAnswerAsync();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        call.Store.BeforeRescueLink = null;
        call.LegIs("");

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);
        await call.PassRowSettleAsync();

        (await call.AssertEscalatedOnceAsync()).Should().Contain("rescue_conversation", call.Entry.RescueId.Value)
            .And.NotContainKey("observed_outcome", "the audit carries one of the two fields, never both");
        await call.AssertRowKeptUnlinkedAsync();
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Deadline_ShouldEscalateNoOutcome_WhenAsteriskAnswersSuccessWithAnEmptyStateAndThisPodHasNoSession()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();
        call.LegIs("");

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.AssertEscalatedOnceAsync();
        call.Rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty("an empty state is not a leg that is up");
    }

    [Fact]
    public async Task Deadline_ShouldEscalateNoOutcomeAndRemoveTheRow_WhenAsteriskReportsNoSuchChannelAndTheRowIsUnlinked()
    {
        using var call = await DialedRescue.CreateAsync();
        call.HoldLiveSession();                               // stale, found by the channel id: Asterisk's answer wins
        call.LegEnded();

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        (await call.AssertEscalatedOnceAsync()).Should().NotContainKey("rescue_conversation");
        (await call.RowAsync()).Should().BeNull("no call is behind the row");
        call.AssertAskedAsteriskAboutTheDialedLeg();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deadline_ShouldTakeTheEndedLegBranch_WhenTheQueryFailsPastTheStaleBoundAndThisPodHasNoSession(bool answerObserved)
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = static () => throw Blip();
        if (answerObserved)
            await call.ReplayAnswerAsync();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        await call.AssertStillInFlightAsync("no link write succeeded");
        call.Rig.Connection.OnGetVar = static _ => throw new TimeoutException("no answer");

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        var audit = await call.AssertEscalatedOnceAsync();
        audit.Should().NotContainKey("rescue_conversation", "no row is kept");
        if (answerObserved)
            audit.Should().Contain("observed_outcome", "answered");
        else
            audit.Should().NotContainKey("observed_outcome");
        (await call.RowAsync()).Should().BeNull();
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Deadline_ShouldLinkAndResolveAnswered_WhenTheLinkSucceedsOnlyPastTheStaleBound()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = static () => throw Blip();
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        call.Store.BeforeRescueLink = null;

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        await call.AssertAnsweredOnceAsync("only a link that still fails past the bound escalates");
    }

    [Fact]
    public async Task Deadline_ShouldNotResolveTheOriginal_WhenTheRowOfALegThatIsUpVanishesBeforeItsLink()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Up");
        call.Store.BeforeRescueLink = () => call.Store.TryRemoveRescueRowAsync(
            call.Rig.Tenant, call.Entry.RescueId, [ConversationState.Queued], requireUnlinked: true, CancellationToken.None)
            .GetAwaiter().GetResult();

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        (await call.AssertEscalatedOnceAsync()).Should().NotContainKey("rescue_conversation", "there is no row to check");
    }

    // Verify P2-2: a dial that left late still rings at the deadline. Only Up is a customer who answered.

    [Theory]
    [InlineData("Ringing")]
    [InlineData("Down")]
    public async Task Deadline_ShouldStayUndecided_WhenTheLegIsNotAnswered(string state)
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs(state);

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.AssertStillInFlightAsync("nobody answered yet");
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeTrue("the outcome can still arrive");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();

        await call.AssertStillInFlightAsync("each sweep asks again until the stale bound");
        call.Rig.Connection.GetVars.Count(a => a.Channel == call.Entry.ChannelId).Should().Be(12, "one query per sweep, 65 s to 120 s");
        call.Rig.Dials.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Ringing")]
    [InlineData("Down")]
    public async Task Outcome_ShouldScheduleTheSecondCall_WhenABusyArrivesAfterAnUndecidedDeadline(string state)
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs(state);
        await call.RunToFirstSweepAfterTheDeadlineAsync();

        await call.ReplayBusyAsync();
        call.LegEnded();
        await call.Rig.RunAsync(TimeSpan.FromSeconds(65));

        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "busy");
        call.Rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty("nobody answered");
        call.Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty();
        call.Rig.Dials.Should().HaveCount(2, "a busy line is called a second time");
        (await call.RowAsync()).Should().BeNull();
    }

    // Verify round 2, finding 1: the leg ends while a sweep asks Asterisk about it, so its outcome is decided after the sweep
    // looked for one and before "No such channel" comes back.

    [Theory]
    [InlineData(0)]                                           // the outcome's own write already scheduled the second call
    [InlineData(1)]                                           // that write failed, so only the sweep can still apply it
    public async Task Deadline_ShouldApplyTheBusyOnce_WhenItIsDecidedDuringTheQuery(int failedWrites)
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Ringing");
        await call.RunToFirstSweepAfterTheDeadlineAsync();
        call.LegEndsDuringTheNextQuery(() =>
        {
            call.Store.BeforeRescueStep = Blips(failedWrites);
            return call.ReplayBusyAsync();
        });

        await call.Rig.RunAsync(TimeSpan.FromSeconds(70));

        await call.AssertBusyAppliedOnceAndCalledAgainAsync();
    }

    [Fact]
    public async Task Deadline_ShouldApplyTheBusyOnce_WhenItsDeliveryIsStillWritingAfterTheQuery()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Ringing");
        await call.RunToFirstSweepAfterTheDeadlineAsync();
        var deliveryAtItsWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sweepDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steps = 0;
        call.Store.BeforeRescueStep = () =>
        {
            if (Interlocked.Increment(ref steps) != 1)
                return;
            deliveryAtItsWrite.SetResult();
            sweepDone.Task.GetAwaiter().GetResult();
        };
        call.LegEndsDuringTheNextQuery(async () =>
        {
            await call.Rig.Connection.ReplayAsync(RescueCapture.Load("probe-busy.v1.json").For(call.Rig.Dials[0]));
            await deliveryAtItsWrite.Task;
        });

        await call.Rig.Worker.SweepOnceAsync(CancellationToken.None);
        sweepDone.SetResult();
        await call.Rig.SettleAsync();
        steps.Should().Be(2, "the delivery and the sweep both wrote the same outcome");
        await call.Rig.RunAsync(TimeSpan.FromSeconds(70));

        await call.AssertBusyAppliedOnceAndCalledAgainAsync();
    }

    // Task 0.12: the stale bound limits when an application may start, not when it ends. A delivery that started before it can
    // wait for the store across it, on a read (no connection yet) or on the write itself, and then race the sweep past it.

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Outcome_ShouldBeDecidedOnce_WhenItsWriteStartsBeforeTheStaleBoundAndEndsAfterIt(bool deliveryWins, bool waitsOnARead)
    {
        using var call = await DialedRescue.CreateAsync();

        await SweepPastTheBoundWhileADeliveryWaitsAsync(call, "probe-busy.v1.json", deliveryWins, waitsOnARead);

        if (deliveryWins)
        {
            await call.Rig.RunAsync(TimeSpan.FromSeconds(70));
            await call.AssertBusyAppliedOnceAndCalledAgainAsync();
            return;
        }

        await call.AssertEscalatedOnceAsync();
        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
        (await call.RowAsync()).Should().BeNull("the observed failure proves nobody is on the call");
        await call.Rig.RunAsync(TimeSpan.FromSeconds(70));    // past the instant a second call would be due
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Outcome_ShouldResolveOnceThoughTheLegEnded_WhenAnAnswersWriteStartsBeforeTheStaleBoundAndWinsAfterIt()
    {
        // The accepted cost (design, Risks): nobody asks whether the customer is still on the line.
        using var call = await DialedRescue.CreateAsync();

        await SweepPastTheBoundWhileADeliveryWaitsAsync(call, "probe-answer.v1.json", deliveryWins: true, waitsOnARead: true);

        await call.AssertAnsweredOnceAsync("the answer this replica heard was written before the sweep decided");
        call.Rig.AuditsOf("conversation.callback.failed").Should().BeEmpty();
        call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse();
    }

    [Fact]
    public async Task Deadline_ShouldResolveAnswered_WhenTheAnswerIsDecidedDuringTheQueryAndItsWriteFailed()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Ringing");
        await call.RunToFirstSweepAfterTheDeadlineAsync();
        call.LegEndsDuringTheNextQuery(() =>
        {
            call.Store.BeforeRescueStep = Blips(1);
            return call.ReplayAnswerAsync();
        });

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        await call.AssertAnsweredOnceAsync("the observed answer is applied, not no_outcome");
        call.Rig.Dials.Should().ContainSingle();
    }

    [Fact]
    public async Task Deadline_ShouldNameTheObservedAnswer_WhenItIsDecidedDuringTheQueryPastTheStaleBound()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Ringing");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        call.LegEndsDuringTheNextQuery(call.ReplayAnswerAsync);

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        (await call.AssertEscalatedOnceAsync()).Should().Contain("observed_outcome", "answered", "an expired outcome is named, and no application of it starts");
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Deadline_ShouldRemoveTheLinkedRow_WhenABusyIsDecidedDuringTheQueryPastTheStaleBound()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();                            // a linked row goes only when a failure was observed
        call.LegIs("Ringing");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        call.LegEndsDuringTheNextQuery(call.ReplayBusyAsync);

        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);

        await call.AssertEscalatedOnceAsync();
        (await call.RowAsync()).Should().BeNull("the observed failure proves nobody is on the call");
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Deadline_ShouldEscalateNoOutcomeWithNoSecondCall_WhenTheBusyIsDecidedOnlyAfterTheSweepThatFoundNoChannel()
    {
        // The accepted limit (design, Risks): Asterisk already dropped the leg and this replica has not heard its outcome yet.
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Ringing");
        await call.RunToFirstSweepAfterTheDeadlineAsync();
        call.LegEnded();

        await call.Rig.Worker.SweepOnceAsync(CancellationToken.None);
        await call.ReplayBusyAsync();
        await call.Rig.RunAsync(TimeSpan.FromSeconds(70));

        await call.AssertEscalatedOnceAsync();
        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
        (await call.RowAsync()).Should().BeNull();
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Outcome_ShouldLinkAndResolveOnce_WhenTheCustomerAnswersAfterAnUndecidedDeadline()
    {
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Ringing");
        await call.RunToFirstSweepAfterTheDeadlineAsync();

        call.LegIs("Up");
        await call.ReplayAnswerAsync();
        await call.Rig.RunAsync(2 * RescueReplayRig.SweepInterval);

        await call.AssertAnsweredOnceAsync("the customer answered a call that left late");
    }

    [Theory]
    [InlineData("Ringing", false)]
    [InlineData("Ringing", true)]
    [InlineData("Down", false)]
    public async Task Deadline_ShouldEscalateNoOutcomeAndKeepTheRow_WhenTheLegIsStillUnansweredPastTheStaleBound(string state, bool linked)
    {
        using var call = await DialedRescue.CreateAsync();
        if (linked)
            await call.LinkRowAsync();
        call.LegIs(state);

        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        (await call.OriginalAsync()).Metadata.Should().Contain(CallbackRescueKeys.DialActionId, call.Entry.ActionId, "still undecided");
        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);
        await call.PassRowSettleAsync();

        (await call.AssertEscalatedOnceAsync()).Should().Contain("rescue_conversation", call.Entry.RescueId.Value)
            .And.NotContainKey("observed_outcome");
        var row = await call.RowAsync();
        row.Should().NotBeNull("the phone may still be answered, so the row is kept");
        row!.State.Should().Be(ConversationState.Queued);
        row.VoiceLinkedId.Should().Be(linked ? call.Entry.ChannelId : null);
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Outcome_ShouldChangeNothingAndLeaveTheKeptRowQueued_WhenABusyIsHeardAfterThePastBoundEscalation()
    {
        // Accepted (design, Risks; audit round 8, F2): the escalation settled the attempt, so this busy is nobody's outcome.
        using var call = await DialedRescue.CreateAsync(withTimeoutWorker: true);
        call.LegIs("Ringing");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);
        (await call.AssertEscalatedOnceAsync()).Should().Contain("rescue_conversation", call.Entry.RescueId.Value);

        call.LegEnded();
        await call.ReplayBusyAsync();
        await call.PassRowSettleAsync();

        await call.AssertRowKeptUnlinkedAsync();
        call.Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
        await call.AssertSettledForGoodAsync();

        await call.Rig.RunAsync(s_queueTimeout);
        (await call.RowAsync())!.State.Should().Be(ConversationState.Abandoned, "the queue timeout ends the row nobody took");
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Outcome_ShouldChangeNothingAndLeaveTheKeptRowQueued_WhenAnAnswerIsHeardAfterThePastBoundEscalation()
    {
        // Spec voice-callback-rescue "An answer heard after the escalation changes nothing on the original".
        using var call = await DialedRescue.CreateAsync();
        call.LegIs("Ringing");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);
        (await call.AssertEscalatedOnceAsync()).Should().Contain("rescue_conversation", call.Entry.RescueId.Value);
        var escalated = await call.OriginalAsync();

        call.LegIs("Up");
        await call.ReplayAnswerAsync();
        await call.PassRowSettleAsync();

        call.Rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty("the escalation settled the attempt");
        (await call.OriginalAsync()).Should().BeEquivalentTo(escalated, "the original stays with the supervisor");
        await call.AssertRowKeptUnlinkedAsync();              // still queued for an agent; its link is the bridge's, absent here
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Deadline_ShouldKeepTheLinkedRowForTheQueueTimeout_WhenAsteriskReportsNoSuchChannelAndNoOutcomeWasObserved()
    {
        // Spec voice-callback-rescue "A rescue conversation that outlives its failed call ends as abandoned": linked when the
        // deadline decided.
        using var call = await DialedRescue.CreateAsync(withTimeoutWorker: true);
        await call.LinkRowAsync();
        call.LegEnded();

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.PassRowSettleAsync();

        (await call.AssertEscalatedOnceAsync()).Should().NotContainKey("rescue_conversation", "only a row kept at the stale bound is named")
            .And.NotContainKey("observed_outcome");
        call.AssertAskedAsteriskAboutTheDialedLeg();
        var kept = await call.RowAsync();
        kept.Should().NotBeNull("the deadline removes only a row linked to no call");
        kept!.State.Should().Be(ConversationState.Queued);
        kept.VoiceLinkedId.Should().Be(call.Entry.ChannelId);
        await call.AssertSettledForGoodAsync();

        await call.Rig.RunAsync(s_queueTimeout);
        (await call.RowAsync())!.State.Should().Be(ConversationState.Abandoned, "the queue timeout ends the row nobody took");
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Outcome_ShouldLeaveTheRowToTheQueueTimeoutAndCallAgain_WhenTheStoreRefusesBothRemovals()
    {
        using var call = await DialedRescue.CreateAsync(withTimeoutWorker: true);
        var refused = 0;
        call.Store.BeforeRescueRemoval = () =>
        {
            refused++;
            throw Blip();
        };
        await call.ReplayBusyAsync();
        await call.PassRowSettleAsync();
        refused.Should().Be(2, "one removal and one repeat");
        call.Store.BeforeRescueRemoval = null;
        await call.AssertRowKeptUnlinkedAsync();

        await call.Rig.RunAsync(s_queueTimeout);

        (await call.RowAsync())!.State.Should().Be(ConversationState.Abandoned);
        call.Rig.AuditsOf("conversation.callback.failed").Where(a => a["outcome_class"] == "busy").Should().ContainSingle();
        call.Rig.Dials.Should().HaveCountGreaterThan(1, "the second call went out when it was due");
    }

    [Fact]
    public async Task Deadline_ShouldKeepTheEscalationAndNotRepeatIt_WhenItsAuditCannotBeWritten()
    {
        using var call = await DialedRescue.CreateAsync();
        var refused = 0;
        call.Rig.Audit.WhenForAnyArgs(a => a.RecordAsync(default!, default!, default!, default!, default!, default!)).Do(_ =>
        {
            refused++;
            throw Blip();
        });

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        await call.AssertEscalatedOnceAsync();                // counts the attempts to write it, which all threw
        refused.Should().Be(2, "the failed and the escalated audit");

        await call.AssertSettledForGoodAsync();
    }

    [Theory]
    [InlineData(CallSessionState.Created, false)]             // an originated leg that rings stays Created in the Sdk
    [InlineData(CallSessionState.Queued, false)]
    [InlineData(CallSessionState.Queued, true)]
    [InlineData(CallSessionState.Connected, true)]
    public async Task Deadline_ShouldStayUndecidedThenKeepTheRow_WhenTheQueryFailsAndThisPodsSessionHasNotEnded(
        CallSessionState session, bool linked)
    {
        using var call = await DialedRescue.CreateAsync();
        if (linked)
            await call.LinkRowAsync();
        call.HoldLiveSession(session);
        call.LegIs("");

        await call.RunToFirstSweepAfterTheDeadlineAsync();
        (await call.OriginalAsync()).Metadata.Should().Contain(CallbackRescueKeys.DialActionId, call.Entry.ActionId, "no session proves an answer");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        (await call.OriginalAsync()).Metadata.Should().Contain(CallbackRescueKeys.DialActionId, call.Entry.ActionId, "still inside the stale bound");
        call.Rig.Audit.ReceivedCalls().Should().BeEmpty("nothing is decided yet");
        await call.Rig.RunAsync(RescueReplayRig.SweepInterval);
        await call.PassRowSettleAsync();

        (await call.AssertEscalatedOnceAsync()).Should().Contain("rescue_conversation", call.Entry.RescueId.Value);
        var row = await call.RowAsync();
        row.Should().NotBeNull("the customer may be on the line, so the row is kept");
        row!.State.Should().Be(ConversationState.Queued);
        row.VoiceLinkedId.Should().Be(linked ? call.Entry.ChannelId : null);
        await call.AssertSettledForGoodAsync();
    }

    [Fact]
    public async Task Deadline_ShouldEscalateNoOutcomeWithNoSecondCall_WhenAReplicaWithoutTheEntryFindsTheLegRingingThenGone()
    {
        // The lease moved: this replica never placed the call, so it hears no outcome of it.
        using var call = await DialedRescue.CreateAsync();
        using var other = new RescueReplayRig(
            call.Store, queueId: call.Rig.QueueId, time: call.Rig.Time, callSessions: Substitute.For<ICallSessionManager>());
        call.Rig.Time.Advance(TimeSpan.FromSeconds(64));
        other.Connection.OnGetVar = static _ => LegStateCapture.Naming("Ringing").Response();

        await other.RunAsync(TimeSpan.FromSeconds(1));
        other.Connection.GetVars.Should().ContainSingle("the first sweep past the deadline asked Asterisk");
        await call.AssertStillInFlightAsync("the phone still rings");
        other.Audit.ReceivedCalls().Should().BeEmpty();
        other.Connection.OnGetVar = null;                     // the leg ended; its busy went to the replica that placed it
        await other.RunAsync(TimeSpan.FromMinutes(3));

        other.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
        other.AuditsOf("conversation.callback.escalated").Should().ContainSingle().Which.Should().Contain("reason", "no_outcome");
        (await call.RowAsync()).Should().BeNull("no call is behind the row");
        other.Dials.Should().BeEmpty();
        call.Rig.Dials.Should().ContainSingle();
    }

    // Verify P3-1, P3-2: a failure this replica observed and could not write is past its stale bound.

    [Theory]
    [InlineData("")]                                          // the query would fail and this pod's session leave it undecided
    [InlineData("Up")]
    [InlineData("Ringing")]
    public async Task Deadline_ShouldEscalateAndAskNothing_WhenTheExpiredOutcomeIsAFailure(string state)
    {
        using var call = await DialedRescue.CreateAsync();
        call.HoldLiveSession();                               // stale: it never ended
        call.LegIs(state);

        await call.ExpireABusyOutcomeAsync();

        (await call.AssertEscalatedOnceAsync()).Should().NotContainKey("rescue_conversation", "no row is kept");
        (await call.RowAsync()).Should().BeNull("nobody is on the line");
        call.Rig.Connection.GetVars.Should().BeEmpty("the observed failure already says what the phone did");
        await call.AssertSettledForGoodAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deadline_ShouldRemoveTheLinkedRow_WhenTheExpiredOutcomeIsAFailure(bool abandoned)
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();                            // the bridge tracked the failed leg
        if (abandoned)
        {
            var row = (await call.RowAsync())!;
            row.TransitionTo(ConversationState.Abandoned, call.Rig.Time.GetUtcNow());
            await call.Store.SaveAsync(row, CancellationToken.None);
        }

        await call.ExpireABusyOutcomeAsync();

        (await call.AssertEscalatedOnceAsync()).Should().NotContainKey("observed_outcome", "only an observed answer is named")
            .And.NotContainKey("rescue_conversation");
        (await call.RowAsync()).Should().BeNull("the observed failure proves nobody is on the call");
    }

    [Fact]
    public async Task Deadline_ShouldAskAsteriskNothing_WhenAnAgentTookTheRow()
    {
        using var call = await DialedRescue.CreateAsync();
        await call.LinkRowAsync();
        var row = (await call.RowAsync())!;
        row.TransitionTo(ConversationState.Offered, call.Rig.Time.GetUtcNow());
        row.TransitionTo(ConversationState.Active, call.Rig.Time.GetUtcNow());
        row.Owner = ConversationOwner.ForAgent(EntityId.New());
        await call.Store.SaveAsync(row, CancellationToken.None);

        await call.RunToFirstSweepAfterTheDeadlineAsync();

        (await call.OriginalAsync()).State.Should().Be(ConversationState.Resolved);
        call.Rig.Connection.GetVars.Should().BeEmpty("an agent served the customer, whatever the leg's state is now");
    }

    internal static NpgsqlException Blip() => new("the store is unreachable", new TimeoutException("a transient store blip"));

    /// <summary>
    /// The outcome of <paramref name="capture"/> is delivered 2 s before the stale bound and waits for the store, on its read of
    /// the original or on its write. The leg ends, the bound passes, and one sweep runs. When the delivery is to win, the sweep
    /// lets it finish just before its own write; otherwise it is let go once the sweep has ended.
    /// </summary>
    private static async Task SweepPastTheBoundWhileADeliveryWaitsAsync(
        DialedRescue call, string capture, bool deliveryWins, bool waitsOnARead)
    {
        call.LegIs("Ringing");
        await call.RunToLastSweepBeforeTheStaleBoundAsync();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storeBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sweeping = new AsyncLocal<bool>();
        var writes = 0;
        void WaitForTheStore()
        {
            waiting.TrySetResult();
            storeBack.Task.GetAwaiter().GetResult();
        }

        call.Store.OnRead(call.Entry.OriginalId, (_, _) =>
        {
            if (waitsOnARead && !sweeping.Value)
                WaitForTheStore();
        });
        call.Store.BeforeRescueStep = () =>
        {
            Interlocked.Increment(ref writes);
            if (!sweeping.Value)
            {
                if (!waitsOnARead)
                    WaitForTheStore();
            }
            else if (deliveryWins)
            {
                storeBack.TrySetResult();
                call.Rig.Observer.WhenIdleAsync().GetAwaiter().GetResult();
            }
        };
        await call.Rig.Connection.ReplayAsync(RescueCapture.Load(capture).For(call.Rig.Dials[0]));
        await waiting.Task;

        call.LegEnded();
        call.Rig.Time.Advance(RescueReplayRig.SweepInterval);
        RescueDialOutcomeObserver.IsPastStaleBound(call.Entry, call.Rig.Time.GetUtcNow()).Should().BeTrue();
        await Task.Run(async () =>                            // off the test's synchronization context
        {
            sweeping.Value = true;
            await call.Rig.Worker.SweepOnceAsync(CancellationToken.None);
        });
        storeBack.TrySetResult();
        await call.Rig.SettleAsync();

        writes.Should().Be(2, "the delivery and the sweep both reached their write");
    }

    private static RescueDialEntry AnotherDial(DialedRescue call)
    {
        var rescueId = EntityId.New();
        var now = call.Rig.Time.GetUtcNow();
        return call.Entry with
        {
            OriginalId = EntityId.New(),
            RescueId = rescueId,
            ActionId = RescueDialEntry.IdFor(rescueId),
            ChannelId = RescueDialEntry.IdFor(rescueId),
            StartedAt = now,
            Deadline = RescueDialEntry.DeadlineFor(now, call.Rig.Rescue.OutcomeMargin),
        };
    }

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
    [Fact]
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
    public const int RowLinkFailedEventId = 9193;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);
    private readonly ICallSessionManager _sessions = Substitute.For<ICallSessionManager>();
    private readonly LogRecordCapture _logs = new();
    private readonly LoggerFactory _loggers;
    private EntityId _originalId = EntityId.New();
    private RescueDialEntry? _entry;
    private bool _linkedByTheBridge;

    private DialedRescue(IConversationStore inner, bool withTimeoutWorker)
    {
        Store = new ProbeConversationStore(inner, detached: true);
        _loggers = new LoggerFactory([_logs]);
        Rig = new RescueReplayRig(
            Store, withTimeoutWorker: withTimeoutWorker, callSessions: _sessions, applierLogger: _loggers.CreateLogger<CallbackRescueOutcomeApplier>());
    }

    public RescueReplayRig Rig { get; }

    public ProbeConversationStore Store { get; }

    public RescueDialEntry Entry => _entry ?? throw new InvalidOperationException("no dial was sent");

    public static async Task<DialedRescue> CreateAsync(IConversationStore? inner = null, bool withTimeoutWorker = false)
    {
        var call = new DialedRescue(inner ?? new InMemoryConversationStore(), withTimeoutWorker);
        call._originalId = await call.Rig.SeedDroppedOriginalAsync();
        await call.Rig.RunAsync(Grace);
        call.Rig.Dials.Should().ContainSingle("the first call goes out once the grace has passed");
        call._entry = RescueDialEntry.FromRecord(call.Rig.Tenant, call._originalId, (await call.OriginalAsync()).Metadata);
        (await call.RowAsync())!.VoiceLinkedId.Should().BeNull();
        return call;
    }

    /// <summary>The applier's log messages of one event.</summary>
    public IReadOnlyList<string> LogsOf(int eventId) => [.. _logs.Records.Where(r => r.EventId.Id == eventId).Select(r => r.Message)];

    public async Task<Conversation> OriginalAsync() => (await Rig.GetAsync(_originalId))!;

    public Task<Conversation?> RowAsync() => Rig.GetAsync(Entry.RescueId);

    public Task ReplayBusyAsync() => Rig.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"), dial: 0);

    public Task ReplayAnswerAsync() => Rig.ReplayAsync(RescueCapture.Load("probe-answer.v1.json"), dial: 0);

    /// <summary>
    /// Asterisk answers <c>CHANNEL(state)</c> of the dialed leg with the captured answer that names <paramref name="state"/>, or,
    /// when it is empty, with the one answer no lab run read: a Success that names no state.
    /// </summary>
    public void LegIs(string state) => Rig.Connection.OnGetVar = asked =>
        asked.Channel == Entry.ChannelId && asked.Variable == "CHANNEL(state)"
            ? state.Length == 0
                ? new GetVarResponse { Response = "Success", Variable = asked.Variable, Value = "" }
                : LegStateCapture.Naming(state).Response()
            : null;

    /// <summary>Asterisk knows no channel by the dialed leg's id (the replay connection's default answer).</summary>
    public void LegEnded() => Rig.Connection.OnGetVar = null;

    /// <summary>
    /// The leg ends while Asterisk is asked about it: <paramref name="during"/> runs to its end inside the next query, which
    /// then answers "No such channel", as every later one does.
    /// </summary>
    public void LegEndsDuringTheNextQuery(Func<Task> during) => Rig.Connection.OnGetVar = _ =>
    {
        LegEnded();
        Task.Run(during).GetAwaiter().GetResult();            // off the test's synchronization context
        return null;
    };

    /// <summary>This pod holds a session of the call that has not ended, by default one that reached the queue.</summary>
    public void HoldLiveSession(CallSessionState state = CallSessionState.Queued)
    {
        var session = RescueReplayRig.Session("s-rescue", Entry.ChannelId, state);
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

    /// <summary>
    /// A busy outcome is observed and every write of it fails until its stale bound; the store then recovers, the first sweep
    /// past the bound runs, and <c>RowSettle</c> passes.
    /// </summary>
    public async Task ExpireABusyOutcomeAsync()
    {
        Store.BeforeRescueStep = static () => throw RescueOutcomeSurvivalTests.Blip();
        await ReplayBusyAsync();
        await RunToLastSweepBeforeTheStaleBoundAsync();
        Store.BeforeRescueStep = null;
        await Rig.RunAsync(RescueReplayRig.SweepInterval);
        await PassRowSettleAsync();
    }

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

    /// <summary>One <c>failed</c> of class busy and nothing else audited, the busy call's row removed, and one second call.</summary>
    public async Task AssertBusyAppliedOnceAndCalledAgainAsync()
    {
        Rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty("the busy was observed, so the attempt has an outcome");
        Rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "busy");
        Rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty();
        Rig.Dials.Should().HaveCount(2, "a busy line is called a second time, once");
        Rig.Observer.IsTracking(Entry.ActionId).Should().BeFalse("the outcome was applied");
        (await RowAsync()).Should().BeNull();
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
