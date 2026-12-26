using Verbara.Platform.Api.Services;
using Verbara.Sdk.Ami.Actions;
using Harness = Verbara.Platform.Api.Tests.Voice.RescueDialOutcome.RescueDialOutcomeObserverTests.Harness;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.1, the race of design D1/D2: a failed dial's outcome can reach the Api
/// 1.4 ms after the channel exists (<c>ami-dut.jsonl:579-583</c>), before the Originate's action response. The routing
/// entry is registered before the send (<see cref="RescueDialOutcomeObserver.DialAsync{TResult}"/>), so the outcome
/// always finds it. The captured busy probe (run 2026-12-21-74005fda) is replayed by the connection itself, from the
/// moment the Originate is written: on the AMI event loop's thread, ahead of the response in the first test, racing it
/// in the second. Widened-window control and repeat-under-load: tasks.md 2.1.
/// </summary>
public sealed class RescueDialOutcomeObserverRaceTests
{
    private const int Rounds = 20;

    [Fact]
    public async Task DialAsync_ShouldRouteTheOutcome_WhenItArrivesBeforeTheActionResponse()
    {
        using var h = new Harness();
        var capture = RescueCapture.Load("probe-busy.v1.json");
        // The connection delivers the dial's events, on another thread, and returns the action response only after them.
        h.Connection.AfterOriginate = sent => Task.Run(() => h.Connection.ReplayAsync(capture.For(sent))).GetAwaiter().GetResult();

        for (var round = 0; round < Rounds; round++)
            await DialAndAssertAsync(h, () => Task.CompletedTask, round);
    }

    [Fact]
    public async Task DialAsync_ShouldRouteTheOutcome_WhenItRacesTheActionResponse()
    {
        using var h = new Harness();
        var capture = RescueCapture.Load("probe-busy.v1.json");
        Task events = Task.CompletedTask;
        // The connection starts delivering the dial's events as it writes the Originate and returns the response at once.
        h.Connection.AfterOriginate = sent => events = Task.Run(() => h.Connection.ReplayAsync(capture.For(sent)));

        for (var round = 0; round < Rounds; round++)
            await DialAndAssertAsync(h, () => events, round);
    }

    private static async Task DialAndAssertAsync(Harness h, Func<Task> eventsDelivered, int round)
    {
        var entry = h.Entry();
        var action = new OriginateAction
        {
            ActionId = entry.ActionId,
            ChannelId = entry.ChannelId,
            Channel = "PJSIP/t-1/sip:55518490001@10.159.84.30",
            Context = "stasis-queue",
            Exten = "s",
            Priority = 1,
            IsAsync = true,
        };

        var response = await h.Observer.DialAsync(
            entry, ct => h.Connection.SendActionAsync(action, ct).AsTask(), CancellationToken.None);
        await eventsDelivered();
        await h.Observer.WhenIdleAsync();

        response.Response.Should().Be("Success", "the action response is returned as the connection gave it");
        h.Sink.Outcomes.Where(o => o.Entry.ActionId == entry.ActionId).Should().ContainSingle(
                $"the dial's outcome is routed even when it arrives before the action response (round {round})")
            .Which.Class.Should().Be(RescueDialOutcomeClass.Busy, $"the leg's cause 17 classes the Reason 0 failure (round {round})");
        h.Observer.IsTracking(entry.ActionId).Should().BeFalse($"a decided dial is forgotten (round {round})");
    }
}
