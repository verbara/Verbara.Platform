using Microsoft.Extensions.Logging;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.InMemory;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.4 (design D2, D3, D4, D11; spec voice-callback-rescue): the outcome
/// application of <see cref="CallbackRescueOutcomeApplier"/>, one test per row of design D3's table and per deadline rule of
/// D2, over the InMemory store. Every change to the original is one transition keyed by the attempt's action id; only its
/// winner audits, publishes, schedules or escalates; an observed failure removes the rescue row won or lost, the deadline
/// only when it won and only an unlinked <c>Queued</c> row, and each removal is repeated once after
/// <c>VoiceRescue:RowSettle</c>. The races over separately loaded Postgres entities are
/// <c>RescueOutcomePostgresRaceTests</c>; the voice bridge as a competing writer is <c>RescueBridgeCompetingWriterTests</c>.
/// </summary>
public sealed class CallbackRescueOutcomeApplierTests
{
    // ─── D3: answered ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldResolveTheOriginalAuditEnqueuedAndLinkTheRow_WhenTheDialIsAnswered()
    {
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(attempt: 2);

        (await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Answered), CancellationToken.None))
            .Should().Be(RescueOutcomeStep.Won);

        var original = (await rig.OriginalAsync(entry))!;
        original.State.Should().Be(ConversationState.Resolved);
        original.Metadata.Should().Contain(CallbackRescueKeys.Enqueued, "true")
            .And.NotContainKey(CallbackRescueKeys.PendingCallbackEval)
            .And.NotContainKey(CallbackRescueKeys.NextAttemptAt)
            .And.NotContainKeys(CallbackRescueKeys.DialRecord);
        rig.AuditsOf("conversation.callback.enqueued").Should().ContainSingle()
            .Which.Should().Contain("attempt", "2").And.Contain("former_agent", rig.FormerAgent.Value);
        rig.AuditsOf("conversation.callback.failed").Should().BeEmpty();
        rig.StateChanges.Should().ContainSingle(e => e.ConversationId == entry.OriginalId.Value && e.NewState == "Resolved");
        var row = (await rig.RowAsync(entry))!;
        row.VoiceLinkedId.Should().Be(entry.ChannelId, "design D4: an originated channel's linked id is its ChannelId");
        row.State.Should().Be(ConversationState.Queued, "the answered call waits in the queue for an agent");
    }

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldKeepTheBridgesLink_WhenTheAnsweredRowIsAlreadyLinked()
    {
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(rowLinkedId: "bridge-linked-id");

        await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Answered), CancellationToken.None);

        (await rig.RowAsync(entry))!.VoiceLinkedId.Should().Be("bridge-linked-id", "an existing link is never replaced");
        (await rig.OriginalAsync(entry))!.State.Should().Be(ConversationState.Resolved);
    }

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldLinkTheRowButChangeNothingOnTheOriginal_WhenTheAnsweredTransitionLoses()
    {
        // A duplicate OriginateResponse, or an answer after a human close: the original moves once; the row is still that
        // call's, so its link holds.
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync();
        await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Answered), CancellationToken.None);

        (await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Answered), CancellationToken.None))
            .Should().Be(RescueOutcomeStep.Lost);
        (await rig.Applier.OnOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Answered), CancellationToken.None))
            .Should().BeTrue("a lost transition returned, so the observer delivers nothing again");

        rig.AuditsOf("conversation.callback.enqueued").Should().ContainSingle("only the winner audits");
        rig.StateChanges.Should().ContainSingle("only the winner publishes");
        (await rig.RowAsync(entry))!.VoiceLinkedId.Should().Be(entry.ChannelId);
    }

    // ─── D3: retryable, undialable ────────────────────────────────────────────

    [Theory]
    [InlineData(17, "busy")]
    [InlineData(19, "no_answer")]
    [InlineData(34, "congestion")]
    public async Task ApplyOutcomeAsync_ShouldAuditFailedRemoveTheRowAndScheduleTheNextCall_WhenARetryableClassIsUnderTheCap(
        int cause, string className)
    {
        var outcomeClass = RescueDialClassifier.ClassOfCause(cause)!.Value;
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(attempt: 1);
        var failedAt = rig.Time.GetUtcNow();

        (await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, outcomeClass, reason: 0, cause: cause), CancellationToken.None))
            .Should().Be(RescueOutcomeStep.Won);

        var failed = rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Subject;
        failed.Should().Contain("outcome_class", className).And.Contain("attempt", "1")
            .And.Contain("cause", cause.ToString(System.Globalization.CultureInfo.InvariantCulture)).And.Contain("reason", "0");
        rig.AuditsOf("conversation.callback.escalated").Should().BeEmpty();
        var original = (await rig.OriginalAsync(entry))!;
        original.State.Should().Be(ConversationState.WrapUp);
        original.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true")
            .And.Contain(CallbackRescueKeys.NextAttemptAt, (failedAt + rig.Rescue.RetryDelays[0]).ToString("O", System.Globalization.CultureInfo.InvariantCulture))
            .And.Contain(CallbackRescueKeys.CallbackAttempts, "1")
            .And.NotContainKeys(CallbackRescueKeys.DialRecord);
        (await rig.RowAsync(entry)).Should().BeNull("the failed dial's rescue row is removed");
    }

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldEscalateMaxAttempts_WhenARetryableFailureReachesTheTenantsCap()
    {
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(attempt: CallbackRescueOutcomeApplier.MaxCallbackAttempts);

        await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.NoAnswer, cause: 19), CancellationToken.None);

        rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_answer");
        rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle()
            .Which.Should().Contain("reason", "max_attempts").And.Contain("attempts", "3");
        var original = (await rig.OriginalAsync(entry))!;
        original.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true")
            .And.NotContainKey(CallbackRescueKeys.PendingCallbackEval).And.NotContainKey(CallbackRescueKeys.NextAttemptAt);
        (await rig.RowAsync(entry)).Should().BeNull();
    }

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldAuditFailedAndEscalateUndialableAtOnce_WhenTheClassIsUndialable()
    {
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(attempt: 1);

        await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Undialable, cause: 21), CancellationToken.None);

        rig.AuditsOf("conversation.callback.failed").Should().ContainSingle()
            .Which.Should().Contain("outcome_class", "undialable").And.Contain("cause", "21");
        rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle().Which.Should().Contain("reason", "undialable");
        (await rig.OriginalAsync(entry))!.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true")
            .And.Contain(CallbackRescueKeys.CallbackAttempts, "1");
        (await rig.RowAsync(entry)).Should().BeNull();
    }

    [Theory]
    [InlineData(ConversationState.Queued)]
    [InlineData(ConversationState.Abandoned)]
    public async Task ApplyOutcomeAsync_ShouldRemoveTheRowButChangeNothingOnTheOriginal_WhenTheFailureTransitionLoses(ConversationState rowState)
    {
        // Design D11: an observed failure proves no answered outcome exists for that attempt, so its row goes whoever won.
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(rowState: rowState, rowLinkedId: rowState == ConversationState.Abandoned ? "linked" : null);
        var stale = entry with { ActionId = "rescue-an-older-attempt" };

        (await rig.Applier.ApplyOutcomeAsync(rig.Outcome(stale, RescueDialOutcomeClass.Busy, cause: 17), CancellationToken.None))
            .Should().Be(RescueOutcomeStep.Lost);

        rig.AuditActions().Should().BeEmpty("only the winner audits");
        (await rig.OriginalAsync(entry))!.Metadata.Should().Contain(CallbackRescueKeys.DialState, CallbackRescueDialState.Accepted);
        (await rig.RowAsync(entry)).Should().BeNull("an observed failure removes the row won or lost");
    }

    [Theory]
    [InlineData(ConversationState.Offered)]
    [InlineData(ConversationState.Active)]
    [InlineData(ConversationState.WrapUp)]
    public async Task ApplyOutcomeAsync_ShouldKeepTheRow_WhenAnAgentTookItBeforeTheFailureWasApplied(ConversationState rowState)
    {
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(rowState: rowState, rowLinkedId: "linked", rowTakenBy: EntityId.New());

        await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Busy, cause: 17), CancellationToken.None);
        await rig.PassRowSettleAsync();

        (await rig.RowAsync(entry))!.State.Should().Be(rowState, "a row an agent took is never removed, whoever calls");
    }

    [Theory]
    [InlineData(5)]                                           // the default
    [InlineData(1)]                                           // the bounds of the setting: the delay is the configured one
    [InlineData(30)]
    public async Task ApplyOutcomeAsync_ShouldRemoveTheRowAgainAfterRowSettle_WhenASaveReCreatedItAfterTheRemoval(int rowSettleSeconds)
    {
        using var rig = new OutcomeApplierRig(rowSettle: TimeSpan.FromSeconds(rowSettleSeconds));
        var entry = await rig.SeedAttemptAsync(rowLinkedId: "linked");
        var loadedByTheBridge = ProbeConversationStore.Copy(await rig.RowAsync(entry))!;

        await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Busy, cause: 17), CancellationToken.None);
        (await rig.RowAsync(entry)).Should().BeNull();
        loadedByTheBridge.TransitionTo(ConversationState.Abandoned, rig.Time.GetUtcNow());
        await rig.Store.SaveAsync(loadedByTheBridge, CancellationToken.None);
        (await rig.RowAsync(entry))!.State.Should().Be(ConversationState.Abandoned, "the bridge's upsert re-created the row");

        rig.Time.Advance(rig.Rescue.RowSettle - TimeSpan.FromMilliseconds(1));
        await rig.Applier.WhenIdleAsync();
        (await rig.RowAsync(entry)).Should().NotBeNull("the repeat waits for VoiceRescue:RowSettle");
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await rig.Applier.WhenIdleAsync();

        (await rig.RowAsync(entry)).Should().BeNull("the settle repeat removes what the bridge re-created");
    }

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldLogEachRowRemovalWithItsPassAndResult_WhenTheFailureRemovesTheRow()
    {
        // Owner ruling 2026-12-23 (Q1 = A): the hardened re-run reads, per rescue row, whether the first pass and the settle
        // repeat each removed it, so a late stale read is told apart from a row written again after the repeat.
        var logger = new RemovalLogger();
        using var rig = new OutcomeApplierRig(logger: logger);
        var entry = await rig.SeedAttemptAsync(rowLinkedId: "linked");

        await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Busy, cause: 17), CancellationToken.None);
        logger.Removals.Should().ContainSingle()
            .Which.Should().Contain(entry.RescueId.Value).And.Contain("first pass").And.Contain("removed: True");
        await rig.PassRowSettleAsync();

        logger.Removals.Should().HaveCount(2);
        logger.Removals[1].Should().Contain(entry.RescueId.Value).And.Contain("settle repeat").And.Contain("removed: False");
    }

    private sealed class RemovalLogger : ILogger<CallbackRescueOutcomeApplier>
    {
        private const int RowRemovalEventId = 9197;
        private readonly Lock _gate = new();
        private readonly List<string> _removals = [];

        public IReadOnlyList<string> Removals
        {
            get
            {
                lock (_gate)
                    return [.. _removals];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id != RowRemovalEventId)
                return;
            lock (_gate)
                _removals.Add(formatter(state, exception));
        }
    }

    // ─── D2: the deadline rules, one by one ───────────────────────────────────

    [Theory]
    [InlineData(ConversationState.WrapUp)]
    [InlineData(ConversationState.Closed)]
    public async Task ApplyDeadlineAsync_ShouldCountTheAttemptAnsweredAndKeepTheRow_WhenAnAgentTookTheRowAndTheCallEnded(ConversationState rowState)
    {
        // Spec "A short answered call whose outcome was lost is kept".
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(rowState: rowState, rowLinkedId: LinkedLeg, rowTakenBy: EntityId.New());

        (await rig.Applier.ApplyDeadlineAsync(entry, CancellationToken.None)).Should().Be(RescueOutcomeStep.Won);
        await rig.PassRowSettleAsync();

        (await rig.RowAsync(entry))!.State.Should().Be(rowState, "the served rescue conversation is kept");
        (await rig.OriginalAsync(entry))!.State.Should().Be(ConversationState.Resolved);
        rig.AuditsOf("conversation.callback.enqueued").Should().ContainSingle().Which.Should().Contain("attempt", "1");
        rig.AuditsOf("conversation.callback.failed").Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyDeadlineAsync_ShouldCountTheAttemptAnswered_WhenTheRowIsLinkedToACallStillUp()
    {
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(rowLinkedId: LinkedLeg);
        rig.CallLiveness.Set(LinkedLeg, RescueCallState.Answered);

        await rig.Applier.ApplyDeadlineAsync(entry, CancellationToken.None);

        (await rig.OriginalAsync(entry))!.State.Should().Be(ConversationState.Resolved);
        rig.AuditsOf("conversation.callback.enqueued").Should().ContainSingle();
        (await rig.RowAsync(entry)).Should().NotBeNull();
    }

    [Fact]
    public async Task ApplyDeadlineAsync_ShouldEscalateNoOutcomeAndKeepTheRow_WhenTheRowIsLinkedAndAbandoned()
    {
        // Spec "An answered call that left the queue before an agent is kept".
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(rowState: ConversationState.Abandoned, rowLinkedId: LinkedLeg);

        (await rig.Applier.ApplyDeadlineAsync(entry, CancellationToken.None)).Should().Be(RescueOutcomeStep.Won);
        await rig.PassRowSettleAsync();

        (await rig.RowAsync(entry))!.State.Should().Be(ConversationState.Abandoned, "a linked row may be a customer who answered");
        AssertNoOutcome(rig);
        (await rig.OriginalAsync(entry))!.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true");
    }

    [Fact]
    public async Task ApplyDeadlineAsync_ShouldEscalateNoOutcomeAndKeepTheRow_WhenTheRowIsLinkedAndQueuedWithNoLiveSession()
    {
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(rowLinkedId: LinkedLeg);

        await rig.Applier.ApplyDeadlineAsync(entry, CancellationToken.None);
        await rig.PassRowSettleAsync();

        (await rig.RowAsync(entry))!.State.Should().Be(ConversationState.Queued,
            "a linked Queued row is closed Abandoned by the queue-timeout sweep, never removed by the deadline");
        AssertNoOutcome(rig);
    }

    [Fact]
    public async Task ApplyDeadlineAsync_ShouldEscalateNoOutcomeAndRemoveTheRow_WhenTheRowIsQueuedAndUnlinked()
    {
        // Spec "The outcome event is lost and no call exists".
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync();

        (await rig.Applier.ApplyDeadlineAsync(entry, CancellationToken.None)).Should().Be(RescueOutcomeStep.Won);

        (await rig.RowAsync(entry)).Should().BeNull("the ghost of a leg the bridge never reached is removed");
        AssertNoOutcome(rig);
    }

    [Fact]
    public async Task ApplyDeadlineAsync_ShouldRemoveNothingAndAuditNothing_WhenTheDeadlineTransitionLoses()
    {
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync();
        var stale = entry with { ActionId = "rescue-an-older-attempt" };

        (await rig.Applier.ApplyDeadlineAsync(stale, CancellationToken.None)).Should().Be(RescueOutcomeStep.Lost);
        await rig.PassRowSettleAsync();

        (await rig.RowAsync(entry))!.State.Should().Be(ConversationState.Queued, "a sweep that lost removes nothing");
        rig.AuditActions().Should().BeEmpty();
    }

    // ─── Competing processors, deterministic interleavings ────────────────────

    [Fact]
    public async Task ApplyDeadlineAsync_ShouldRemoveNothing_WhenTheAnsweredOutcomeWinsAndTheCallEndsAfterTheSweepClassedIt()
    {
        // Spec "A deadline that lost to an answered outcome removes nothing": the sweep classes no_outcome from its read
        // (Queued, unlinked: the bridge's read lost), the answered transition wins and links the row, the call ends (the
        // bridge saves the row Abandoned), then the sweep resumes: its transition loses and it removes nothing.
        var inner = new InMemoryConversationStore();
        var probe = new ProbeConversationStore(inner, detached: true);
        using var sweep = new OutcomeApplierRig(probe);
        using var observer = new OutcomeApplierRig(inner);
        var entry = await sweep.SeedAttemptAsync();
        var armed = 1;
        probe.OnRead(entry.RescueId, (row, _) =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 0)
                return;
            row!.State.Should().Be(ConversationState.Queued);
            row.VoiceLinkedId.Should().BeNull("the sweep classes no_outcome from this read");
            observer.Applier.ApplyOutcomeAsync(observer.Outcome(entry, RescueDialOutcomeClass.Answered), CancellationToken.None)
                .GetAwaiter().GetResult().Should().Be(RescueOutcomeStep.Won);
            var ended = ProbeConversationStore.Copy(inner.GetByIdAsync(OutcomeApplierRig.Tenant, entry.RescueId, CancellationToken.None).GetAwaiter().GetResult())!;
            ended.TransitionTo(ConversationState.Abandoned, observer.Time.GetUtcNow());
            inner.SaveAsync(ended, CancellationToken.None).GetAwaiter().GetResult();
        });

        (await sweep.Applier.ApplyDeadlineAsync(entry, CancellationToken.None)).Should().Be(RescueOutcomeStep.Lost);
        await sweep.PassRowSettleAsync();

        var row = (await inner.GetByIdAsync(OutcomeApplierRig.Tenant, entry.RescueId, CancellationToken.None))!;
        row.Should().NotBeNull("the rescue row survives");
        row.State.Should().Be(ConversationState.Abandoned);
        row.VoiceLinkedId.Should().Be(entry.ChannelId);
        (await inner.GetByIdAsync(OutcomeApplierRig.Tenant, entry.OriginalId, CancellationToken.None))!.State
            .Should().Be(ConversationState.Resolved);
        observer.AuditsOf("conversation.callback.enqueued").Should().ContainSingle("the original is resolved once");
        sweep.AuditActions().Should().BeEmpty("no failed audit for the attempt");
        observer.AuditsOf("conversation.callback.failed").Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldChangeNothingOnTheOriginal_WhenTheReArmWonAgainstALateOutcome()
    {
        // The deadline escalated no_outcome, the supervisor re-arms, then the dial's late busy outcome arrives.
        using var rig = new OutcomeApplierRig();
        var entry = await rig.SeedAttemptAsync(rowLinkedId: LinkedLeg);
        await rig.Applier.ApplyDeadlineAsync(entry, CancellationToken.None);
        (await rig.ReArmAsync(entry)).Should().BeTrue();
        var reArmed = (await rig.OriginalAsync(entry))!.Metadata.ToDictionary(kv => kv.Key, kv => kv.Value);
        var audits = rig.AuditActions().Count;

        (await rig.Applier.ApplyOutcomeAsync(rig.Outcome(entry, RescueDialOutcomeClass.Busy, cause: 17), CancellationToken.None))
            .Should().Be(RescueOutcomeStep.Lost);

        (await rig.OriginalAsync(entry))!.Metadata.Should().BeEquivalentTo(reArmed, "a late outcome changes nothing after the re-arm");
        rig.AuditActions().Should().HaveCount(audits);
        (await rig.ReArmAsync(entry)).Should().BeFalse("the re-arm is a transition from stuck, applied once");
    }

    private const string LinkedLeg = "rescue-linked-leg";

    private static void AssertNoOutcome(OutcomeApplierRig rig)
    {
        rig.AuditsOf("conversation.callback.failed").Should().ContainSingle()
            .Which.Should().Contain("outcome_class", CallbackRescueOutcomeApplier.NoOutcomeClass).And.NotContainKey("cause");
        rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle().Which.Should().Contain("reason", "no_outcome");
        rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty();
    }
}
