using FluentAssertions;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Stores;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// <see cref="RescueRowRemovalStoreContract"/> against <see cref="PostgresConversationStore"/> and
/// <see cref="PostgresMessageStore"/> on a real Postgres (a fresh database per test, every migration applied):
/// rescue-callback-follows-the-dial-outcome task 1.8 (design D11's removal rule).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRescueRowRemovalStoreTests : RescueRowRemovalStoreContract, IClassFixture<ConversationClockFixture>
{
    private readonly ConversationClockFixture _fixture;

    public PostgresRescueRowRemovalStoreTests(ConversationClockFixture fixture) => _fixture = fixture;

    protected override async Task<(IConversationStore Conversations, IMessageStore Messages)> NewStoresAsync()
    {
        var dataSource = await _fixture.CreateDatabaseAsync();
        return (new PostgresConversationStore(dataSource), new PostgresMessageStore(dataSource));
    }
}

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.8 (design D11, "the bridge is a competing writer of the rescue row"):
/// the voice bridge and the observer are two pods over one database, each with its own
/// <see cref="PostgresConversationStore"/> and its own loaded entity. The bridge loads the rescue row, the observer
/// removes it, the bridge saves its loaded copy whole (the upsert re-creates the row), and the observer repeats the
/// removal once after the settle. After both, no rescue row is left. Without the repeat a save that lands after the
/// removal leaves the row behind (the widened-window control of task 1.8 runs this class with a delay at
/// <see cref="BridgeWindow"/>).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRescueRowRemovalRaceTests : IClassFixture<ConversationClockFixture>
{
    private const int Rounds = 25;

    // The bridge's window between its load and its save. Zero here: the race is whatever scheduling gives.
    private static readonly TimeSpan BridgeWindow = TimeSpan.Zero;

    // The settle repeat of design D11 (the processor that removed the row removes it once more after VoiceRescue:RowSettle).
    // The design's premise is that every bridge save has landed by then, so here the repeat waits for the bridge itself: a
    // fixed wait let a save on a loaded host land after the repeat, which is a RowSettle too short, not this race.
    private static readonly bool SettleRepeat = true;

    private readonly ConversationClockFixture _fixture;
    private readonly ITestOutputHelper _output;

    public PostgresRescueRowRemovalRaceTests(ConversationClockFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    /// <summary>
    /// The observer's removal on an observed failure, racing the bridge's saves, then its settle repeat once
    /// <paramref name="bridgeDone"/>; returns (first, repeat).
    /// </summary>
    private static async Task<(bool First, bool Repeat)> ObserverRemovesAsync(
        PostgresConversationStore observer, Conversation row, Task bridgeLoaded, Task bridgeDone)
    {
        await bridgeLoaded;
        var first = await observer.TryRemoveRescueRowAsync(
            RescueRowRemovalStoreContract.Tenant, row.ConversationId, RescueRowRemovalStoreContract.ObserverStates,
            requireUnlinked: false, CancellationToken.None);
        if (!SettleRepeat)
            return (first, false);
        await bridgeDone;
        var repeat = await observer.TryRemoveRescueRowAsync(
            RescueRowRemovalStoreContract.Tenant, row.ConversationId, RescueRowRemovalStoreContract.ObserverStates,
            requireUnlinked: false, CancellationToken.None);
        return (first, repeat);
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldLeaveNoRescueRow_WhenTheBridgeCallEndSaveRacesTheRemoval()
    {
        var dataSource = await _fixture.CreateDatabaseAsync();
        var bridgePod = new PostgresConversationStore(dataSource);
        var observerPod = new PostgresConversationStore(dataSource);
        var recreated = 0;

        for (var round = 0; round < Rounds; round++)
        {
            var linkedId = $"linked-{Guid.NewGuid():N}";
            var row = RescueRowRemovalStoreContract.NewRescueRow(linkedId: linkedId);
            await bridgePod.SaveAsync(row, CancellationToken.None);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var bridge = Task.Run(async () =>
            {
                var mine = await RescueRowRemovalStoreContract.BridgeEndLoadAsync(bridgePod, linkedId);
                loaded.SetResult();
                if (mine is null)
                    return;
                await Task.Delay(BridgeWindow); // fence-allow: SIMULATED-WORK — the bridge's window between its load and its save (zero here; the widened-window control sets it)
                await RescueRowRemovalStoreContract.BridgeEndSaveAsync(bridgePod, mine);
            });
            var observer = Task.Run(() => ObserverRemovesAsync(observerPod, row, loaded.Task, bridge));
            await Task.WhenAll(bridge, observer);

            var (first, repeat) = await observer;
            first.Should().BeTrue($"the observer removes the row of the failed dial (round {round})");
            if (repeat) recreated++;
            (await observerPod.GetByIdAsync(RescueRowRemovalStoreContract.Tenant, row.ConversationId, CancellationToken.None))
                .Should().BeNull($"no rescue row is left after the settle repeat (round {round})");
        }

        // Not asserted (scheduling decides it); recorded so a run shows how often the save re-created the row.
        _output.WriteLine($"call-end race: the bridge's save re-created the row in {recreated}/{Rounds} rounds");
    }

    [Fact]
    public async Task TryRemoveRescueRowAsync_ShouldLeaveNoRescueRow_WhenTheBridgeLinkSaveRacesTheRemoval()
    {
        var dataSource = await _fixture.CreateDatabaseAsync();
        var bridgePod = new PostgresConversationStore(dataSource);
        var observerPod = new PostgresConversationStore(dataSource);
        var recreated = 0;

        for (var round = 0; round < Rounds; round++)
        {
            var linkedId = $"linked-{Guid.NewGuid():N}";
            var row = RescueRowRemovalStoreContract.NewRescueRow();
            await bridgePod.SaveAsync(row, CancellationToken.None);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var bridge = Task.Run(async () =>
            {
                // CallStarted: load by id, stamp the link, save whole; then the call's CallEnded, serialized after it.
                var mine = await bridgePod.GetByIdAsync(RescueRowRemovalStoreContract.Tenant, row.ConversationId, CancellationToken.None);
                loaded.SetResult();
                if (mine is null)
                    return;
                await Task.Delay(BridgeWindow); // fence-allow: SIMULATED-WORK — the bridge's window between its load and its save (zero here; the widened-window control sets it)
                await RescueRowRemovalStoreContract.BridgeLinkSaveAsync(bridgePod, mine, linkedId);
                var atEnd = await RescueRowRemovalStoreContract.BridgeEndLoadAsync(bridgePod, linkedId);
                if (atEnd is null)
                    return;
                atEnd.VoiceLinkedId.Should().NotBeNull("a row the link re-created is linked, never Queued and unlinked");
                await RescueRowRemovalStoreContract.BridgeEndSaveAsync(bridgePod, atEnd);
            });
            var observer = Task.Run(() => ObserverRemovesAsync(observerPod, row, loaded.Task, bridge));
            await Task.WhenAll(bridge, observer);

            var (first, repeat) = await observer;
            first.Should().BeTrue($"the observer removes the row of the failed dial (round {round})");
            if (repeat) recreated++;
            (await observerPod.GetByIdAsync(RescueRowRemovalStoreContract.Tenant, row.ConversationId, CancellationToken.None))
                .Should().BeNull($"no rescue row is left after the settle repeat (round {round})");
        }

        _output.WriteLine($"link race: the bridge's saves re-created the row in {recreated}/{Rounds} rounds");
    }
}
