using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.4 (design D11, "the bridge is a competing writer of the rescue row";
/// spec "A voice bridge save after the removal does not leave the row"): the real <see cref="VoiceConversationBridge"/>
/// over the same store as the rescue (through a detached probe, so it loads its own copy as a Postgres read does), driven
/// by the failed leg's call start and call end, against the applier's removal of the failed dial's rescue row. The bridge
/// saves the row it loaded whole, so a removal between its load and its save is undone; the settle repeat removes what it
/// re-created, and the re-created row is never one an agent can be offered unlinked. The widened-window control of the
/// race test (a delay between the bridge's load and its save) is in tasks.md 2.4.
/// </summary>
public sealed class RescueBridgeCompetingWriterTests
{
    private const int Rounds = 20;
    private const string SessionId = "s-rescue-leg";
    private const string LegChannel = "PJSIP/t-1-00000042";
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    [Fact]
    public async Task HandleEventAsync_ShouldLeaveNoRescueRowAndNeverAQueuedOne_WhenTheCallEndSaveLoadedTheRowBeforeTheRemoval()
    {
        using var call = await FailedCallAsync();
        await call.Bridge.LinkOutboundCallAsync(call.Session, LegChannel);
        (await call.RowAsync())!.VoiceLinkedId.Should().Be(call.Entry.ChannelId, "the bridge linked the leg at its call start");
        var states = new List<ConversationState?>();
        call.Probe.BeforeSave(call.Entry.RescueId, Once(async () =>
        {
            await call.ApplyBusyAsync();
            states.Add((await call.RowAsync())?.State);
        }));

        await call.Bridge.HandleEventAsync(call.Ended());
        var recreated = await call.RowAsync();

        states.Should().Equal([null], "the applier removed the row between the bridge's load and its save");
        recreated.Should().NotBeNull("the call-end upsert re-created the row it loaded before the removal");
        recreated!.State.Should().Be(ConversationState.Abandoned, "never a Queued row an agent could be offered");
        await call.PassRowSettleAsync();
        (await call.RowAsync()).Should().BeNull("the settle repeat removes what the bridge re-created");
    }

    [Fact]
    public async Task HandleEventAsync_ShouldLeaveTheRowAbandoned_WhenTheCallEndSaveEndsAfterTheSettleRepeat()
    {
        // The accepted limit of the one settle repeat (rescue-callback-follow-ups design, Risks; audit round 8, F2): nothing
        // removes a row that a slower save re-creates. It is never one an agent could be offered, and the rescue goes on.
        using var call = await FailedCallAsync();
        await call.Bridge.LinkOutboundCallAsync(call.Session, LegChannel);
        var states = new List<ConversationState?>();
        call.Probe.BeforeSave(call.Entry.RescueId, Once(async () =>
        {
            await call.ApplyBusyAsync();
            await call.PassRowSettleAsync();
            states.Add((await call.RowAsync())?.State);
        }));

        await call.Bridge.HandleEventAsync(call.Ended());
        states.Add((await call.RowAsync())?.State);
        for (var i = 0; i < 3; i++)
            await call.PassRowSettleAsync();

        states.Should().Equal([null, ConversationState.Abandoned], "both removals ran before the save, which re-created the row");
        (await call.RowAsync())!.State.Should().Be(ConversationState.Abandoned, "no third removal is made");
        call.Audits("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "busy");
        (await call.OriginalAsync())!.Metadata.Should().ContainKey(CallbackRescueKeys.NextAttemptAt, "the second call is scheduled all the same");
    }

    [Fact]
    public async Task LinkOutboundCallAsync_ShouldLeaveNoRescueRowAndNeverAQueuedUnlinkedOne_WhenTheLinkLoadedTheRowBeforeTheRemoval()
    {
        // Spec audit round 3, F2: the link save re-creates the row Queued AND linked until the call's CallEnded, serialized
        // after it under the bridge's per-call lock, saves it Abandoned.
        using var call = await FailedCallAsync();
        var rows = new List<(ConversationState State, string? Linked)?>();
        async Task SnapshotAsync() => rows.Add(await call.RowAsync() is { } r ? (r.State, r.VoiceLinkedId) : null);
        call.Probe.BeforeSave(call.Entry.RescueId, Once(async () =>
        {
            await call.ApplyBusyAsync();
            await SnapshotAsync();
        }));

        await call.Bridge.LinkOutboundCallAsync(call.Session, LegChannel);
        await SnapshotAsync();
        await call.Bridge.HandleEventAsync(call.Ended());
        await SnapshotAsync();
        await call.PassRowSettleAsync();
        await SnapshotAsync();

        rows.Should().Equal(
            null,
            (ConversationState.Queued, call.Entry.ChannelId),
            (ConversationState.Abandoned, call.Entry.ChannelId),
            null);
    }

    [Fact]
    public async Task HandleEventAsync_ShouldLeaveNoRescueRow_WhenTheCallEndRacesTheRemovalOfAFailedDial()
    {
        for (var round = 0; round < Rounds; round++)
        {
            using var call = await FailedCallAsync();
            await call.Bridge.LinkOutboundCallAsync(call.Session, LegChannel);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = Task.Run(async () =>
            {
                await start.Task;
                await call.Bridge.HandleEventAsync(call.Ended());
            });
            var observer = Task.Run(async () =>
            {
                await start.Task;
                await call.ApplyBusyAsync();
            });

            start.SetResult();
            await Task.WhenAll(bridge, observer);
            var afterBoth = await call.RowAsync();
            await call.PassRowSettleAsync();

            afterBoth?.State.Should().Be(ConversationState.Abandoned, $"a row the bridge re-created is Abandoned (round {round})");
            (await call.RowAsync()).Should().BeNull($"no rescue row is left once VoiceRescue:RowSettle has passed (round {round})");
        }
    }

    private static Func<Conversation, Task> Once(Func<Task> action)
    {
        var armed = 1;
        return _ => Interlocked.Exchange(ref armed, 0) == 1 ? action() : Task.CompletedTask;
    }

    /// <summary>One rescue call sent by the real worker and originator (its row saved Queued and unlinked, not yet decided).</summary>
    private static async Task<FailedCall> FailedCallAsync()
    {
        var inner = new InMemoryConversationStore();
        var rig = new RescueReplayRig(inner);
        var original = await rig.SeedDroppedOriginalAsync();
        await rig.RunAsync(Grace);
        var dial = rig.Dials.Should().ContainSingle().Subject;
        var record = (await rig.GetAsync(original))!.Metadata;
        var entry = RescueDialEntry.FromRecord(rig.Tenant, original, record)!;
        entry.ChannelId.Should().Be(dial.ChannelId);
        rig.Connection.GetVarValue = variable => variable switch
        {
            "VERBARA_OUTBOUND_ID" => entry.RescueId.Value,
            "TENANT_ID" => rig.Tenant.Value,
            _ => null,
        };
        var probe = new ProbeConversationStore(inner, detached: true);
        var session = RescueReplayRig.Session(SessionId, dial.ChannelId!);
        var sessions = Substitute.For<ICallSessionManager>();
        sessions.GetById(SessionId).Returns(session);
        return new FailedCall(rig, probe, rig.CreateBridge(sessions, probe), session, entry);
    }

    private sealed class FailedCall(
        RescueReplayRig rig, ProbeConversationStore probe, VoiceConversationBridge bridge, CallSession session, RescueDialEntry entry)
        : IDisposable
    {
        public ProbeConversationStore Probe { get; } = probe;

        public VoiceConversationBridge Bridge { get; } = bridge;

        public CallSession Session { get; } = session;

        public RescueDialEntry Entry { get; } = entry;

        public Task<Conversation?> RowAsync() => rig.Store.GetByIdAsync(rig.Tenant, Entry.RescueId, CancellationToken.None);

        public Task<Conversation?> OriginalAsync() => rig.Store.GetByIdAsync(rig.Tenant, Entry.OriginalId, CancellationToken.None);

        public IReadOnlyList<IReadOnlyDictionary<string, string>> Audits(string action) => rig.AuditsOf(action);

        /// <summary>The observer's outcome of the failed leg: busy (Reason 0, the leg's cause 17).</summary>
        public Task<RescueOutcomeStep> ApplyBusyAsync() =>
            rig.Applier.ApplyOutcomeAsync(
                new Verbara.Platform.Api.Services.RescueDialOutcome(Entry, RescueDialOutcomeClass.Busy, 0, 17, rig.Time.GetUtcNow()), CancellationToken.None);

        public CallEndedEvent Ended() =>
            new(SessionId, RescueReplayRig.PrimaryNode, rig.Time.GetUtcNow(), null, TimeSpan.FromSeconds(1), null);

        public async Task PassRowSettleAsync()
        {
            rig.Time.Advance(rig.Rescue.RowSettle);
            await rig.SettleAsync();
        }

        public void Dispose() => rig.Dispose();
    }
}
