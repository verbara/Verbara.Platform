using NSubstitute;
using Verbara.Platform.Conversations;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.5: red-first regression tests, written against the unfixed code from
/// the lab's captured AMI frames (M-wire). Today the rescue takes the Originate's action response ("successfully
/// queued") as the outcome, so every failed dial is audited <c>conversation.callback.enqueued</c> and the original is
/// resolved (phase 0 cell (a), 270/270). Each test replays one capture through the real worker, originator and Pro
/// executor (<see cref="RescueReplayRig"/>) and asserts what the design promises the customer's phone decides
/// (design D1-D4, D11; spec voice-callback-rescue).
/// </summary>
[Trait("RedFirst", RedFirstFactAttribute.Change)]
public sealed class RescueDialOutcomeRedFirstTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    // (a) A retryable failure: the probe's busy dial (Reason 0, the leg's Hangup cause 17).
    [RedFirstFact("tasks 2.1-2.4 apply the observed outcome")]
    public async Task SweepOnceAsync_ShouldKeepTheOriginalPendingAndScheduleTheNextCall_WhenTheCapturedDialIsBusy()
    {
        using var rig = new RescueReplayRig();
        var original = await rig.SeedDroppedOriginalAsync();

        await rig.RunAsync(Grace);
        rig.Dials.Should().ContainSingle("the first call goes out once the grace has passed");
        await rig.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"));
        await rig.RunAsync(TimeSpan.FromSeconds(50));

        rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty(
            "a busy line was not answered, so nothing was queued for an agent");
        var parked = await rig.GetAsync(original);
        parked!.State.Should().Be(ConversationState.WrapUp, "the rescue still owns the original while it retries");
        parked.Metadata.Should().Contain("pendingCallbackEval", "true");
        parked.Metadata.Should().NotContainKey("callbackStuck");
        rig.AuditsOf("conversation.callback.failed").Should().ContainSingle()
            .Which.Should().Contain("cause", "17", "the busy cause is read from the dialed leg's Hangup");
        (await rig.RescueRowsAsync()).Should().BeEmpty("the failed dial's rescue row is removed");
        rig.Dials.Should().ContainSingle("the second call waits VoiceRescue:RetryDelays[0] = 1 min after the failure");

        await rig.RunAsync(TimeSpan.FromSeconds(15));

        rig.Dials.Should().HaveCount(2, "a busy line is retried once its delay has passed");
    }

    // (a') The captured reject of run 2026-12-20-99490829 (Reason 0, cause 21): undialable under design D3 rule 3 here,
    // because the unfixed image set no ChannelId and the leg's Hangup cannot be paired (no cause, an early failure).
    [RedFirstFact("tasks 2.1-2.4 apply the observed outcome")]
    public async Task SweepOnceAsync_ShouldEscalateUndialableWithoutASecondCall_WhenTheCapturedDialIsRejected()
    {
        using var rig = new RescueReplayRig();
        var original = await rig.SeedDroppedOriginalAsync();

        await rig.RunAsync(Grace);
        await rig.ReplayAsync(RescueCapture.Load("rescue-reject.v1.json"));
        await rig.RunAsync(TimeSpan.FromMinutes(7));

        rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty("a rejected call reached no customer");
        var parked = await rig.GetAsync(original);
        parked!.State.Should().Be(ConversationState.WrapUp, "an escalated original waits for the supervisor");
        parked.Metadata.Should().Contain("callbackStuck", "true");
        rig.AuditsOf("conversation.callback.escalated").Should().ContainSingle()
            .Which.Should().Contain("reason", "undialable");
        rig.Dials.Should().ContainSingle("an undialable number is never called again");
        (await rig.RescueRowsAsync()).Should().BeEmpty("the failed dial's rescue row is removed");
    }

    // (b) An answered dial whose call-start read (GetVar VERBARA_OUTBOUND_ID) returned empty: the outcome links the row.
    [RedFirstFact("task 2.4 links the answered rescue by its ChannelId (design D4)")]
    public async Task SweepOnceAsync_ShouldLinkTheRescueRowToTheCall_WhenTheDialIsAnsweredAndTheCallStartReadWasEmpty()
    {
        using var rig = new RescueReplayRig();
        await rig.SeedDroppedOriginalAsync();
        await rig.RunAsync(Grace);
        var capture = RescueCapture.Load("probe-answer.v1.json");
        var frames = capture.For(rig.Dials.Single());
        var leg = frames[0].RawFields!;

        // The bridge's CallStarted link reads the outbound id from the leg and gets nothing back.
        var sessions = Substitute.For<ICallSessionManager>();
        var session = RescueReplayRig.Session("s-rescue", leg["Linkedid"]);
        sessions.GetById("s-rescue").Returns(session);
        await rig.CreateBridge(sessions).LinkOutboundCallAsync(session, leg["Channel"]);
        await rig.Connection.ReplayAsync(frames);
        await rig.RunAsync(TimeSpan.FromSeconds(10));

        var row = (await rig.RescueRowsAsync()).Should().ContainSingle().Subject;
        row.VoiceLinkedId.Should().NotBeNullOrEmpty("an answered rescue is linked by its outcome when the bridge's read lost");
        row.VoiceLinkedId.Should().Be(rig.Dials.Single().ChannelId, "the originated leg's linked id is its own uniqueid, the ChannelId");
        rig.AuditsOf("conversation.callback.enqueued").Should().ContainSingle();
    }

    // (c) The probe's reject (Reason 0; the leg's Hangup cause 21 carries Uniqueid = ChannelId), replayed in capture order.
    [RedFirstFact("tasks 2.1-2.4 read the cause from the dialed leg")]
    public async Task SweepOnceAsync_ShouldAuditAnUndialableFailureWithItsCause_WhenTheCapturedLegIsRejected()
    {
        using var rig = new RescueReplayRig();
        await rig.SeedDroppedOriginalAsync();

        await rig.RunAsync(Grace);
        await rig.ReplayAsync(RescueCapture.Load("probe-reject.v1.json"));
        await rig.RunAsync(TimeSpan.FromSeconds(10));

        var failed = rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Subject;
        failed.Should().Contain("outcome_class", "undialable");
        failed.Should().Contain("cause", "21");
        rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty();
    }

    // (c) companion: the unfixed rescue's own reject, whose leg kept its own Uniqueid (no ChannelId) and whose response
    // carries Uniqueid <unknown>: no cause is paired (the response's Uniqueid is never a key), and after the cause wait
    // the early Reason 0 is undialable with no cause in the audit.
    [RedFirstFact("tasks 2.1-2.4 read the cause from the dialed leg")]
    public async Task SweepOnceAsync_ShouldAuditUndialableWithoutACause_WhenTheLegKeepsItsOwnUniqueid()
    {
        using var rig = new RescueReplayRig();
        await rig.SeedDroppedOriginalAsync();

        await rig.RunAsync(Grace);
        await rig.ReplayAsync(RescueCapture.Load("rescue-reject.v1.json"));
        await rig.RunAsync(TimeSpan.FromSeconds(10));

        var failed = rig.AuditsOf("conversation.callback.failed").Should().ContainSingle().Subject;
        failed.Should().Contain("outcome_class", "undialable");
        failed.Should().NotContainKey("cause", "a Hangup whose Uniqueid is not the ChannelId is never paired");
    }

    // tasks.md 0.5 item (3): the reject@5 ghost. A rejected dial whose leg died before the bridge's read left an
    // unlinked Queued rescue row (10/10 at 5 ms and at 20 ms in run 74005fda); design D11's removal rule removes it.
    [RedFirstFact("tasks 1.8 and 2.4 remove the failed dial's row (design D11)")]
    public async Task SweepOnceAsync_ShouldLeaveNoRescueRow_WhenTheCapturedRejectLeftAGhostRow()
    {
        using var rig = new RescueReplayRig();
        await rig.SeedDroppedOriginalAsync();

        await rig.RunAsync(Grace);
        (await rig.RescueRowsAsync()).Should().ContainSingle("the rescue row is saved before the Originate (#759)")
            .Which.State.Should().Be(ConversationState.Queued);
        await rig.ReplayAsync(RescueCapture.Load("rescue-reject-ghost.v1.json"));
        await rig.RunAsync(TimeSpan.FromSeconds(10));

        (await rig.RescueRowsAsync()).Should().BeEmpty(
            "a rejected dial leaves no Queued rescue row behind, linked or not, once VoiceRescue:RowSettle has passed");
    }
}
