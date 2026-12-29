using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Live.Server;
using DialOutcome = Verbara.Platform.Api.Services.RescueDialOutcome;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.1: <see cref="RescueDialOutcomeObserver"/> (design D1, D3;
/// Platform/ADR-0054 §1, §3). Events go through the primary connection's <c>OnEvent</c> exactly as the Sdk delivers them
/// (<see cref="ReplayAmiConnection"/>); time is a <see cref="FakeTimeProvider"/>; the classified outcomes are read from a
/// recording sink once <see cref="RescueDialOutcomeObserver.WhenIdleAsync"/> says every delivery ran.
/// </summary>
public sealed class RescueDialOutcomeObserverTests : IDisposable
{
    private static readonly TimeSpan Wait = new VoiceRescueOptions().HangupCauseWait;
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    // ---- subscription ----------------------------------------------------------------------------------------------

    [Fact]
    public void Constructor_ShouldNotSubscribe_WhenNothingWasRegistered()
    {
        _h.Connection.EventHandlerCount.Should().Be(0, "the observer subscribes on first use, never at construction");
    }

    [Fact]
    public void Register_ShouldSubscribeOnce_WhenTheFirstDialIsRegistered()
    {
        _h.Observer.Register(_h.Entry()).Should().BeTrue();
        _h.Observer.Register(_h.Entry()).Should().BeTrue();
        _h.Observer.EnsureObserving();

        _h.Connection.EventHandlerCount.Should().Be(1, "one OnEvent handler serves every dial");
    }

    [Fact]
    public void Register_ShouldKeepTheEntry_WhenNoPrimaryServerExists()
    {
        using var observer = Harness.CreateObserver(
            new VerbaraServerPool(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance),
            new RecordingSink(), new FakeTimeProvider());
        var entry = _h.Entry();

        observer.Register(entry).Should().BeTrue("a host without AMI registers without throwing");
        observer.IsTracking(entry.ActionId).Should().BeTrue();
    }

    // ---- captured frames (M-wire: verbara-lab run 2026-12-21-74005fda, task 1.5 fixtures) ----------------------------

    [Fact]
    public async Task Handle_ShouldClassBusyWithCause17_WhenTheCapturedProbeBusyIsReplayed()
    {
        var entry = _h.Register();

        await _h.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"), entry);

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.Busy);
        outcome.Reason.Should().Be(0);
        outcome.Cause.Should().Be(17);
        outcome.IsRetryable.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_ShouldClassUndialableWithCause21_WhenTheCapturedProbeRejectIsReplayed()
    {
        var entry = _h.Register();

        await _h.ReplayAsync(RescueCapture.Load("probe-reject.v1.json"), entry);

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.Undialable);
        outcome.Cause.Should().Be(21);
        outcome.ClassName.Should().Be("undialable");
    }

    [Fact]
    public async Task Handle_ShouldClassAnswered_WhenTheCapturedProbeAnswerIsReplayed()
    {
        var entry = _h.Register();

        await _h.ReplayAsync(RescueCapture.Load("probe-answer.v1.json"), entry);

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.Answered);
        outcome.Reason.Should().Be(4);
        outcome.Cause.Should().BeNull();
    }

    [Fact]
    public async Task Handle_ShouldNotPairTheCauseByTheResponseUniqueid_WhenTheLegKeepsItsOwnUniqueid()
    {
        // The unfixed rescue's own reject (run 2026-12-20-99490829): response Uniqueid "<unknown>", the leg's Hangup
        // under its own uniqueid. The ActionID routes the response; nothing pairs the cause.
        var entry = _h.Register();

        await _h.ReplayAsync(RescueCapture.Load("rescue-reject.v1.json"), entry);
        _h.Sink.Outcomes.Should().BeEmpty("a Reason 0 failure waits for its leg's cause");
        await _h.AdvanceAsync(Wait);

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.Undialable, "an early failure with no cause is undialable (rule 3)");
        outcome.Cause.Should().BeNull("the response's Uniqueid is never a key");
    }

    // ---- event order and the cause wait ----------------------------------------------------------------------------

    [Fact]
    public async Task Handle_ShouldDecideAtOnce_WhenTheHangupArrivesBeforeTheResponse()
    {
        var entry = _h.Register();

        await _h.SendAsync(Harness.Hangup(entry.ChannelId, 21));
        _h.Sink.Outcomes.Should().BeEmpty("a Hangup alone decides nothing");
        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.Undialable);
        outcome.Cause.Should().Be(21);
    }

    [Fact]
    public async Task Handle_ShouldDecideOnTheHangup_WhenTheHangupArrivesAfterTheResponse()
    {
        var entry = _h.Register();

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId));
        _h.Sink.Outcomes.Should().BeEmpty("a Reason 0 failure waits for the leg's cause");
        await _h.SendAsync(Harness.Hangup(entry.ChannelId, 17));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.Busy);
        outcome.Cause.Should().Be(17);
    }

    [Fact]
    public async Task Handle_ShouldClassUndialable_WhenNoHangupArrivesWithinTheWaitBeforeTheRingTimeout()
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(2));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId));
        await _h.AdvanceAsync(Wait - TimeSpan.FromMilliseconds(1));
        _h.Sink.Outcomes.Should().BeEmpty("the wait has not passed");
        await _h.AdvanceAsync(TimeSpan.FromMilliseconds(1));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.Undialable);
        outcome.Cause.Should().BeNull();
    }

    [Theory]
    [InlineData(30.0)]
    [InlineData(31.5)]
    public async Task Handle_ShouldClassNoAnswer_WhenNoHangupArrivesWithinTheWaitAtOrAfterTheRingTimeout(double seconds)
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(seconds));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId));
        await _h.AdvanceAsync(Wait);

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.NoAnswer);
        outcome.Cause.Should().BeNull();
    }

    [Theory]
    [InlineData(29.999)]
    [InlineData(30.0)]
    [InlineData(31.5)]
    public async Task Handle_ShouldClassNoAnswerWithCause19_WhenAReason3ResponseIsFollowedByHangupCause19(double seconds)
    {
        // Q2 = B (owner ruling 2026-12-23): a ring timeout reported as Reason 3 waits for its leg's cause like Reason 0/1,
        // so cause 19 names no_answer by rule 2 and the class never rests on the 30 s elapsed-time margin.
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(seconds));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 3, entry.ChannelId));
        _h.Sink.Outcomes.Should().BeEmpty("a Reason 3 failure waits for the leg's cause");
        await _h.SendAsync(Harness.Hangup(entry.ChannelId, 19));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.NoAnswer);
        outcome.Reason.Should().Be(3);
        outcome.Cause.Should().Be(19);
    }

    [Theory]
    [InlineData(29.999, "undialable")]
    [InlineData(30.0, "no_answer")]
    public async Task Handle_ShouldDecideReason3ByTheElapsedTimeOnlyAfterTheWait_WhenNoHangupArrives(double seconds, string expected)
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(seconds));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 3, entry.ChannelId));
        await _h.AdvanceAsync(Wait - TimeSpan.FromMilliseconds(1));
        _h.Sink.Outcomes.Should().BeEmpty("a Reason 3 failure waits up to HangupCauseWait for a cause");
        await _h.AdvanceAsync(TimeSpan.FromMilliseconds(1));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.ClassName.Should().Be(expected);
        outcome.Cause.Should().BeNull();
    }

    [Theory]
    [InlineData(16)]
    [InlineData(26)]
    public async Task Handle_ShouldClassNoAnswer_WhenReason0CarriesACauseWithNoClassAtTheRingTimeout(int cause)
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(30));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId), Harness.Hangup(entry.ChannelId, cause));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.NoAnswer);
        outcome.Cause.Should().Be(cause);
        outcome.IsRetryable.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_ShouldClassUndialable_WhenCause21ArrivesAfterTheRingTimeout()
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(31));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId), Harness.Hangup(entry.ChannelId, 21));

        _h.Sink.Outcomes.Should().ContainSingle()
            .Which.Class.Should().Be(RescueDialOutcomeClass.Undialable, "rule 2 (a named cause) wins over the elapsed-time rule");
    }

    [Theory]
    [InlineData(5, "busy")]
    [InlineData(8, "congestion")]
    public async Task Handle_ShouldDecideAtOnceByTheReason_WhenTheReasonNamesBusyOrCongestion(int reason, string expected)
    {
        var entry = _h.Register();

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", reason, entry.ChannelId));

        _h.Sink.Outcomes.Should().ContainSingle().Which.ClassName.Should().Be(expected);
    }

    [Theory]
    [InlineData(17, "busy")]
    [InlineData(18, "no_answer")]
    [InlineData(19, "no_answer")]
    [InlineData(34, "congestion")]
    [InlineData(38, "congestion")]
    [InlineData(41, "congestion")]
    [InlineData(42, "congestion")]
    [InlineData(1, "undialable")]
    [InlineData(3, "undialable")]
    [InlineData(21, "undialable")]
    [InlineData(22, "undialable")]
    [InlineData(28, "undialable")]
    public async Task Handle_ShouldClassTheFailureByTheLegCause_WhenTheCauseIsInTheMapping(int cause, string expected)
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(5));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId), Harness.Hangup(entry.ChannelId, cause));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.ClassName.Should().Be(expected);
        outcome.Cause.Should().Be(cause);
    }

    [Fact]
    public async Task Handle_ShouldIgnoreTheAnsweredLegsHangup_WhenTheCallEndsAfterTheAnswer()
    {
        var entry = _h.Register();

        await _h.SendAsync(Harness.Response(entry.ActionId, "Success", 4, entry.ChannelId));
        await _h.AdvanceAsync(TimeSpan.FromMinutes(3));
        await _h.SendAsync(Harness.Hangup(entry.ChannelId, 16));
        await _h.AdvanceAsync(Wait);

        _h.Sink.Outcomes.Should().ContainSingle().Which.Class.Should().Be(RescueDialOutcomeClass.Answered);
        _h.Observer.IsTracking(entry.ActionId).Should().BeFalse("a decided dial is forgotten");
    }

    // ---- routing ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Handle_ShouldIgnoreTheEvent_WhenItsIdIsUnknown()
    {
        var entry = _h.Register();

        await _h.SendAsync(
            Harness.Response("rescue-someone-else", "Failure", 5, "rescue-someone-else"),
            Harness.Hangup("1797733707.29", 17),
            Harness.Event(("Event", "Newchannel"), ("Uniqueid", entry.ChannelId), ("Channel", "PJSIP/t-1-00000033")),
            Harness.Event(("Event", "VarSet"), ("Uniqueid", entry.ChannelId), ("Variable", "TENANT_ID"), ("Value", "m1")),
            Harness.Event(("Response", "Failure"), ("ActionID", entry.ActionId)));
        await _h.AdvanceAsync(Wait);

        _h.Sink.Outcomes.Should().BeEmpty();
        _h.Observer.IsTracking(entry.ActionId).Should().BeTrue("the dial is still waiting for its own outcome");
    }

    [Fact]
    public async Task Handle_ShouldApplyTheOutcomeOnce_WhenTheResponseIsDuplicated()
    {
        var entry = _h.Register();

        await _h.SendAsync(
            Harness.Response(entry.ActionId, "Failure", 5, entry.ChannelId),
            Harness.Response(entry.ActionId, "Failure", 5, entry.ChannelId),
            Harness.Hangup(entry.ChannelId, 17),
            Harness.Hangup(entry.ChannelId, 17));
        await _h.AdvanceAsync(Wait);

        _h.Sink.Outcomes.Should().ContainSingle().Which.Class.Should().Be(RescueDialOutcomeClass.Busy);
    }

    [Fact]
    public async Task Handle_ShouldKeepTheFirstCause_WhenTheHangupIsDuplicatedBeforeTheResponse()
    {
        var entry = _h.Register();

        await _h.SendAsync(
            Harness.Hangup(entry.ChannelId, 17),
            Harness.Hangup(entry.ChannelId, 16),
            Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId));

        _h.Sink.Outcomes.Should().ContainSingle().Which.Cause.Should().Be(17);
    }

    [Fact]
    public async Task Handle_ShouldTakeTheTenantFromTheEntry_WhenTheEventNamesAnotherTenant()
    {
        var entry = _h.Register();

        await _h.SendAsync(Harness.Event(
            ("Event", "OriginateResponse"), ("ActionID", entry.ActionId), ("Response", "Failure"), ("Reason", "5"),
            ("Uniqueid", entry.ChannelId), ("Tenantid", "intruder")));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Entry.Tenant.Should().Be(new TenantId("m1"));
        outcome.Entry.OriginalId.Should().Be(entry.OriginalId);
        outcome.Entry.RescueId.Should().Be(entry.RescueId);
        outcome.Entry.Attempt.Should().Be(entry.Attempt);
    }

    [Fact]
    public async Task RegisterFromRecord_ShouldRouteALateEvent_WhenTheEntryIsRebuiltFromTheDurableRecord()
    {
        var rescueId = EntityId.New();
        var actionId = RescueDialEntry.IdFor(rescueId);
        var startedAt = _h.Time.GetUtcNow();
        var record = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CallbackRescueKeys.PendingCallbackEval] = "true",
            [CallbackRescueKeys.DialRescueId] = rescueId.Value,
            [CallbackRescueKeys.DialActionId] = actionId,
            [CallbackRescueKeys.DialAttempt] = "2",
            [CallbackRescueKeys.DialState] = "accepted",
            [CallbackRescueKeys.DialStartedAt] = startedAt.ToString("O", CultureInfo.InvariantCulture),
            [CallbackRescueKeys.DialDeadline] = (startedAt + TimeSpan.FromSeconds(62)).ToString("O", CultureInfo.InvariantCulture),
        };
        var original = EntityId.New();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(12));

        _h.Observer.RegisterFromRecord(new TenantId("m1"), original, record).Should().BeTrue();
        _h.Observer.RegisterFromRecord(new TenantId("m1"), original, record).Should().BeFalse("one entry per action id");
        await _h.SendAsync(Harness.Hangup(actionId, 17), Harness.Response(actionId, "Failure", 0, actionId));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.Class.Should().Be(RescueDialOutcomeClass.Busy);
        outcome.Entry.OriginalId.Should().Be(original);
        outcome.Entry.RescueId.Should().Be(rescueId);
        outcome.Entry.Attempt.Should().Be(2);
        outcome.Entry.ChannelId.Should().Be(actionId, "ActionId = ChannelId (design D1)");
        outcome.Entry.StartedAt.Should().Be(startedAt);
    }

    [Theory]
    [InlineData(CallbackRescueKeys.DialRescueId)]
    [InlineData(CallbackRescueKeys.DialActionId)]
    [InlineData(CallbackRescueKeys.DialAttempt)]
    [InlineData(CallbackRescueKeys.DialStartedAt)]
    [InlineData(CallbackRescueKeys.DialDeadline)]
    public void RegisterFromRecord_ShouldRegisterNothing_WhenTheRecordLacksAKey(string missing)
    {
        var record = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CallbackRescueKeys.DialRescueId] = "r1",
            [CallbackRescueKeys.DialActionId] = "rescue-r1",
            [CallbackRescueKeys.DialAttempt] = "1",
            [CallbackRescueKeys.DialStartedAt] = "2026-12-21T04:00:00.0000000+00:00",
            [CallbackRescueKeys.DialDeadline] = "2026-12-21T04:01:02.0000000+00:00",
        };
        record.Remove(missing);

        _h.Observer.RegisterFromRecord(new TenantId("m1"), EntityId.New(), record).Should().BeFalse();
        _h.Connection.EventHandlerCount.Should().Be(0, "nothing was registered, so nothing subscribed");
    }

    [Fact]
    public async Task Register_ShouldDropAnUndecidedEntry_WhenItsDeadlinePassedLongAgo()
    {
        var stale = _h.Register();
        await _h.AdvanceAsync(stale.Deadline - _h.Time.GetUtcNow() + RescueDialOutcomeObserver.StaleAfterDeadline + TimeSpan.FromSeconds(1));

        _h.Register();

        _h.Observer.IsTracking(stale.ActionId).Should().BeFalse("the deadline sweep has settled it");
    }

    [Fact]
    public async Task Forget_ShouldDropTheEntryAndItsWait_WhenTheDialIsSettledElsewhere()
    {
        var entry = _h.Register();
        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId));

        _h.Observer.Forget(entry.ActionId);
        await _h.AdvanceAsync(Wait);
        await _h.SendAsync(Harness.Hangup(entry.ChannelId, 17));

        _h.Sink.Outcomes.Should().BeEmpty();
    }

    [Fact]
    public async Task Dispose_ShouldUnsubscribeAndDeliverNothing_WhenAWaitOrAnEventComesAfterIt()
    {
        var waiting = _h.Register();
        var late = _h.Register();
        await _h.SendAsync(Harness.Response(waiting.ActionId, "Failure", 0, waiting.ChannelId));

        _h.Observer.Dispose();
        _h.Connection.EventHandlerCount.Should().Be(0);
        await _h.AdvanceAsync(Wait);
        _h.Observer.Handle(Harness.Response(late.ActionId, "Failure", 5, late.ChannelId));
        await _h.Observer.WhenIdleAsync();

        _h.Sink.Outcomes.Should().BeEmpty();
        _h.Observer.Register(_h.Entry()).Should().BeFalse("a disposed observer registers nothing");
        _h.Connection.EventHandlerCount.Should().Be(0);
    }

    [Fact]
    public async Task Handle_ShouldKeepRouting_WhenTheSinkThrows()
    {
        _h.Sink.ThrowOnce = true;
        var first = _h.Register();
        var second = _h.Register();

        await _h.SendAsync(Harness.Response(first.ActionId, "Failure", 5, first.ChannelId));
        await _h.SendAsync(Harness.Response(second.ActionId, "Failure", 8, second.ChannelId));

        _h.Sink.Outcomes.Should().ContainSingle().Which.Entry.ActionId.Should().Be(second.ActionId);
    }

    // ---- rescue-callback-follow-ups task 2.2 (design D4): a decided outcome is kept until its transition returned ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deliver_ShouldRepeatAfterEachDelayAndThenKeepTheEntry_WhenTheTransitionNeverReturns(bool throws)
    {
        var deliveredAt = new List<double>();
        var start = _h.Time.GetUtcNow();
        _h.Sink.OnDelivery = _ =>
        {
            deliveredAt.Add((_h.Time.GetUtcNow() - start).TotalSeconds);
            if (throws)
                throw new InvalidOperationException("the store is down");
            return false;
        };
        var entry = _h.Register();

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 5, entry.ChannelId));
        for (var second = 0; second < 120; second++)
            await _h.AdvanceAsync(TimeSpan.FromSeconds(1));

        deliveredAt.Should().Equal([0, 1, 4, 14], "one delivery and one after each of 1 s, 3 s and 10 s");
        _h.Observer.IsTracking(entry.ActionId).Should().BeTrue("the deadline sweep still has to apply it");
        _h.Observer.TryGetDecided(entry.ActionId, _h.Time.GetUtcNow())!.Outcome.Class.Should().Be(RescueDialOutcomeClass.Busy);
    }

    [Fact]
    public async Task Handle_ShouldIgnoreTheEvents_WhenTheOutcomeIsDecidedAndNotApplied()
    {
        var deliveries = 0;
        _h.Sink.OnDelivery = _ => { deliveries++; return false; };
        var entry = _h.Register();
        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 5, entry.ChannelId));

        await _h.SendAsync(
            Harness.Response(entry.ActionId, "Success", 4, entry.ChannelId), Harness.Hangup(entry.ChannelId, 21));

        deliveries.Should().Be(1, "a duplicate response delivers nothing");
        var decided = _h.Observer.TryGetDecided(entry.ActionId, _h.Time.GetUtcNow())!.Outcome;
        decided.Class.Should().Be(RescueDialOutcomeClass.Busy, "the first response decided the dial");
        decided.Cause.Should().BeNull();
        _h.Observer.Register(entry).Should().BeFalse("the entry is kept, so the sweep's rebuild does not reset it");
    }

    [Fact]
    public async Task TryGetDecided_ShouldMarkTheOutcomeExpiredAndKeepIt_WhenTheStaleBoundPassedWithNoRegistration()
    {
        _h.Sink.OnDelivery = static _ => false;
        var entry = _h.Register();
        _h.Observer.TryGetDecided(entry.ActionId, _h.Time.GetUtcNow()).Should().BeNull("no outcome arrived yet");
        await _h.SendAsync(Harness.Response(entry.ActionId, "Success", 4, entry.ChannelId));
        var bound = entry.Deadline + RescueDialOutcomeObserver.StaleAfterDeadline;

        _h.Observer.TryGetDecided(entry.ActionId, bound)!.Expired.Should().BeFalse("the bound itself still applies");
        for (var read = 0; read < 2; read++)
        {
            var decided = _h.Observer.TryGetDecided(entry.ActionId, bound + TimeSpan.FromTicks(1));
            decided.Should().NotBeNull("reading it never removes it");
            decided!.Expired.Should().BeTrue();
            decided.Outcome.Class.Should().Be(RescueDialOutcomeClass.Answered);
        }

        _h.Observer.Forget(entry.ActionId);
        _h.Observer.TryGetDecided(entry.ActionId, bound).Should().BeNull();
    }

    [Fact]
    public async Task Deliver_ShouldStop_WhenTheStaleBoundPassedBeforeTheNextRedelivery()
    {
        var deliveries = 0;
        _h.Sink.OnDelivery = _ => { deliveries++; return false; };
        var entry = _h.Register();
        await _h.AdvanceAsync(entry.Deadline + RescueDialOutcomeObserver.StaleAfterDeadline - _h.Time.GetUtcNow() - TimeSpan.FromSeconds(2));
        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 5, entry.ChannelId));

        for (var second = 0; second < 20; second++)
            await _h.AdvanceAsync(TimeSpan.FromSeconds(1));

        deliveries.Should().Be(2, "the re-delivery at 1 s is inside the bound, the one at 4 s is past it");
        _h.Observer.IsTracking(entry.ActionId).Should().BeTrue();
    }

    [Fact]
    public async Task Forget_ShouldCancelTheNextRedelivery_WhenTheDeadlineSettledTheAttempt()
    {
        var deliveries = 0;
        _h.Sink.OnDelivery = _ => { deliveries++; return false; };
        var entry = _h.Register();
        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 5, entry.ChannelId));

        _h.Observer.Forget(entry.ActionId);
        await _h.AdvanceAsync(TimeSpan.FromSeconds(20));

        deliveries.Should().Be(1);
    }

    // ---- spec voice-callback-rescue: "The failure cause is read from the dialed leg" -------------------------------

    [Fact]
    public async Task Handle_ShouldClassBusyWithCause17AndRetry_WhenABusyArrivesAsReason0()
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(3));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId), Harness.Hangup(entry.ChannelId, 17));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.ClassName.Should().Be("busy");
        outcome.Cause.Should().Be(17);
        outcome.IsRetryable.Should().BeTrue("the worker schedules the second call (task 2.4)");
    }

    [Fact]
    public async Task Handle_ShouldClassUndialableAndNotRetry_WhenTheHangupArrivesBeforeTheOutcome()
    {
        var entry = _h.Register();

        await _h.SendAsync(Harness.Hangup(entry.ChannelId, 21), Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.ClassName.Should().Be("undialable");
        outcome.IsRetryable.Should().BeFalse("the rescue is escalated undialable (task 2.4)");
    }

    [Fact]
    public async Task Handle_ShouldClassUndialableWithNoCause_WhenNoHangupCauseArrivesWithinTheWait()
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(TimeSpan.FromSeconds(2));

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId));
        await _h.AdvanceAsync(Wait);

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.ClassName.Should().Be("undialable");
        outcome.IsRetryable.Should().BeFalse("no further call is placed");
        outcome.Cause.Should().BeNull("the audit carries no cause");
    }

    // ---- spec voice-callback-rescue: "A ring timeout is classed as no answer" --------------------------------------

    [Fact]
    public async Task Handle_ShouldClassNoAnswerAndRetry_WhenARingTimeoutReportsReason0WithCause16()
    {
        var entry = _h.Register();
        await _h.AdvanceAsync(RescueDialClassifier.RingTimeout);

        await _h.SendAsync(Harness.Response(entry.ActionId, "Failure", 0, entry.ChannelId), Harness.Hangup(entry.ChannelId, 16));

        var outcome = _h.Sink.Outcomes.Should().ContainSingle().Subject;
        outcome.ClassName.Should().Be("no_answer");
        outcome.IsRetryable.Should().BeTrue("a second call is scheduled (task 2.4)");
    }

    /// <summary>The observer over a replay connection, a fake clock and a recording sink.</summary>
    internal sealed class Harness : IDisposable
    {
        public Harness()
        {
            Pool = new VerbaraServerPool(Substitute.For<IAmiConnectionFactory>(), NullLoggerFactory.Instance);
            Pool.AddExistingServer("primary", new VerbaraServer(Connection, NullLogger<VerbaraServer>.Instance));
            Observer = CreateObserver(Pool, Sink, Time);
        }

        public FakeTimeProvider Time { get; } = new(DateTimeOffset.Parse("2026-12-21T04:00:00Z", CultureInfo.InvariantCulture));

        public ReplayAmiConnection Connection { get; } = new();

        public VerbaraServerPool Pool { get; }

        public RecordingSink Sink { get; } = new();

        public RescueDialOutcomeObserver Observer { get; }

        public static RescueDialOutcomeObserver CreateObserver(VerbaraServerPool pool, IRescueDialOutcomeSink sink, TimeProvider time) =>
            new(pool, sink, Options.Create(new VoiceRescueOptions()), time, NullLogger<RescueDialOutcomeObserver>.Instance);

        /// <summary>A dial persisted now, with the design's deadline (2 s + 30 s + 30 s).</summary>
        public RescueDialEntry Entry()
        {
            var rescueId = EntityId.New();
            var id = RescueDialEntry.IdFor(rescueId);
            var now = Time.GetUtcNow();
            return new RescueDialEntry
            {
                Tenant = new TenantId("m1"),
                OriginalId = EntityId.New(),
                RescueId = rescueId,
                Attempt = 1,
                ActionId = id,
                ChannelId = id,
                StartedAt = now,
                Deadline = now + TimeSpan.FromSeconds(62),
            };
        }

        public RescueDialEntry Register()
        {
            var entry = Entry();
            Observer.Register(entry).Should().BeTrue();
            return entry;
        }

        public async Task SendAsync(params ManagerEvent[] events)
        {
            await Connection.ReplayAsync(events);
            await Observer.WhenIdleAsync();
        }

        public Task ReplayAsync(RescueCapture capture, RescueDialEntry entry) =>
            SendAsync([.. capture.For(new OriginateAction { ActionId = entry.ActionId, ChannelId = entry.ChannelId })]);

        public async Task AdvanceAsync(TimeSpan by)
        {
            Time.Advance(by);
            await Observer.WhenIdleAsync();
        }

        public static ManagerEvent Event(params (string Key, string Value)[] fields)
        {
            var raw = fields.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            raw.TryGetValue("Event", out var name);
            return new ManagerEvent { EventType = name, RawFields = raw };
        }

        public static ManagerEvent Response(string actionId, string response, int reason, string uniqueId) => Event(
            ("Event", "OriginateResponse"), ("Privilege", "call,all"), ("ActionID", actionId), ("Response", response),
            ("Channel", "PJSIP/t-1/sip:55518490001@10.159.84.30"), ("Context", "stasis-queue"), ("Exten", "s"),
            ("Reason", reason.ToString(CultureInfo.InvariantCulture)), ("Uniqueid", uniqueId));

        public static ManagerEvent Hangup(string uniqueId, int cause) => Event(
            ("Event", "Hangup"), ("Privilege", "call,all"), ("Channel", "PJSIP/t-1-00000033"), ("Uniqueid", uniqueId),
            ("Linkedid", uniqueId), ("Cause", cause.ToString(CultureInfo.InvariantCulture)), ("Cause-txt", "x"));

        public void Dispose() => Observer.Dispose();
    }

    /// <summary>Records every outcome; <see cref="ThrowOnce"/> makes the first delivery throw.</summary>
    internal sealed class RecordingSink : IRescueDialOutcomeSink
    {
        private readonly ConcurrentQueue<DialOutcome> _outcomes = new();
        private int _throwOnce;

        public bool ThrowOnce
        {
            get => Volatile.Read(ref _throwOnce) == 1;
            set => Volatile.Write(ref _throwOnce, value ? 1 : 0);
        }

        public IReadOnlyList<DialOutcome> Outcomes => [.. _outcomes];

        /// <summary>
        /// When set, decides each delivery before it is recorded: whether the transition returned, or a throw
        /// (rescue-callback-follow-ups task 2.2).
        /// </summary>
        public Func<DialOutcome, bool>? OnDelivery { get; set; }

        public Task<bool> OnOutcomeAsync(DialOutcome outcome, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _throwOnce, 0) == 1)
                throw new InvalidOperationException("the store is down");
            var returned = OnDelivery?.Invoke(outcome) ?? true;
            if (returned)
                _outcomes.Enqueue(outcome);
            return Task.FromResult(returned);
        }
    }
}
