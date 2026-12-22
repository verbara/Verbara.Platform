using Verbara.Platform.Conversations;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.3, the race of design D2 between the send step and the outcome: a
/// failed dial's outcome can reach the Api 1.4 ms after the channel exists (<c>ami-dut.jsonl:579-583</c>), before the
/// Originate's action response, so the observer may apply it while the worker is still waiting for the executor. The
/// attempt is committed before the send and the accepted step is a transition from <c>sending</c> under this attempt's
/// action id, so whichever order the two writes land in, the outcome stands: one <c>failed</c> audit, the record cleared,
/// the next call scheduled. The real worker, originator, Pro executor, observer and applier run over the replay rig; the
/// connection replays the captured busy probe (run 2026-12-21-74005fda) on another thread from the moment the Originate
/// is written: ahead of the response in the first test, racing it in the second. Widened-window control and
/// repeat-under-load: tasks.md 2.3.
/// </summary>
public sealed class CallbackRescueSendRaceTests
{
    private const int Rounds = 20;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    [Fact]
    public async Task SweepOnceAsync_ShouldKeepTheOutcome_WhenItIsAppliedBeforeTheActionResponse()
    {
        for (var round = 0; round < Rounds; round++)
        {
            using var rig = new RescueReplayRig();
            var capture = RescueCapture.Load("probe-busy.v1.json");
            // The events are delivered, and the outcome handed to the applier, before the action response returns.
            rig.Connection.AfterOriginate = sent =>
                Task.Run(async () =>
                {
                    await rig.Connection.ReplayAsync(capture.For(sent));
                    await rig.Observer.WhenIdleAsync();
                }).GetAwaiter().GetResult();

            await SendAndAssertAsync(rig, () => Task.CompletedTask, round);
        }
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldKeepTheOutcome_WhenItRacesTheActionResponse()
    {
        for (var round = 0; round < Rounds; round++)
        {
            using var rig = new RescueReplayRig();
            var capture = RescueCapture.Load("probe-busy.v1.json");
            Task events = Task.CompletedTask;
            // The events start as the Originate is written; the action response returns at once.
            rig.Connection.AfterOriginate = sent => events = Task.Run(() => rig.Connection.ReplayAsync(capture.For(sent)));

            await SendAndAssertAsync(rig, () => events, round);
        }
    }

    private static async Task SendAndAssertAsync(RescueReplayRig rig, Func<Task> eventsDelivered, int round)
    {
        var original = await rig.SeedDroppedOriginalAsync();

        await rig.RunAsync(Grace);
        await eventsDelivered();
        await rig.SettleAsync();

        rig.Dials.Should().ContainSingle($"one call is placed (round {round})");
        rig.AuditsOf("conversation.callback.failed").Should().ContainSingle($"the outcome is applied once (round {round})")
            .Which.Should().Contain("outcome_class", "busy", $"the leg's cause 17 classes it (round {round})");
        rig.AuditsOf("conversation.callback.enqueued").Should().BeEmpty($"a busy line reached no one (round {round})");
        var stored = await rig.GetAsync(original);
        stored!.State.Should().Be(ConversationState.WrapUp);
        stored.Metadata.Should().NotContainKey(CallbackRescueKeys.DialState,
            $"the send step that lost to the outcome changes nothing (round {round})");
        stored.Metadata.Should().Contain(CallbackRescueKeys.CallbackAttempts, "1", $"call 1 is counted once (round {round})");
        stored.Metadata.Should().ContainKey(CallbackRescueKeys.NextAttemptAt, $"the second call is scheduled (round {round})");
        stored.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true");
        stored.Metadata.Should().NotContainKey(CallbackRescueKeys.CallbackStuck);
    }
}
