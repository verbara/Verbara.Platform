using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.AgentAssist;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// A Testcontainers Postgres (<c>postgres:18-alpine</c>) with the real embedded <c>Storage.Postgres</c> migrations, one
/// container for the class and a fresh database per test; each processor of a test gets its own data source and its own
/// <see cref="IConversationStore"/>, so it loads its own entities as a separate pod does.
/// </summary>
public sealed class RescuePostgresFixture : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _owned = [];
    private IContainer? _container;

    private string ConnectionStringFor(string database) =>
        $"Host={_container!.Hostname};Port={_container.GetMappedPublicPort(5432)};" +
        $"Database={database};Username=postgres;Password=postgres";

    public async Task InitializeAsync()
    {
        _container = new ContainerBuilder("postgres:18-alpine")
            .WithEnvironment("POSTGRES_PASSWORD", "postgres")
            .WithEnvironment("POSTGRES_DB", "postgres")
            .WithPortBinding(5432, true)
            // `-h 127.0.0.1` probes over TCP: the entrypoint first runs a socket-only temporary server.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilCommandIsCompleted("pg_isready", "-U", "postgres", "-h", "127.0.0.1"))
            .Build();
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
            await owned.DisposeAsync();
        if (_container is not null)
            await _container.DisposeAsync();
    }

    /// <summary>A new database with every migration applied; returns its name.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"rescue_{Guid.NewGuid():N}";
        await using (var admin = NpgsqlDataSource.Create(ConnectionStringFor("postgres")))
        await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
            await cmd.ExecuteNonQueryAsync();
        await using var migrate = NpgsqlDataSource.Create(ConnectionStringFor(name));
        await PostgresAgentAssistCallClaimLiveDbTests.ApplyMigrationsAsync(migrate);
        return name;
    }

    /// <summary>A plain connection to <paramref name="database"/>, for a test that acts on the server itself.</summary>
    public async Task<NpgsqlConnection> OpenAsync(string database)
    {
        var connection = new NpgsqlConnection(ConnectionStringFor(database) + ";Pooling=false");
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>A conversation store of its own (its own data source) over database <paramref name="database"/>.</summary>
    public IConversationStore StoreFor(string database)
    {
        var dataSource = NpgsqlDataSource.Create(ConnectionStringFor(database));
        var services = new ServiceCollection().AddPostgresStorage(dataSource).BuildServiceProvider();
        _owned.Add(services);
        _owned.Add(dataSource);
        return services.GetRequiredService<IConversationStore>();
    }
}

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.4 (design D11; spec "One processor applies each rescue step", "A
/// failed dial's rescue conversation is removed without touching a served one"): competing processors of one rescue
/// attempt, each over its own Postgres store and its own loaded entities, started together on the thread pool: the
/// observer against the deadline sweep, a duplicate <c>OriginateResponse</c>, the deadline sweep against an answered
/// outcome whose call then ends, the supervisor's re-arm against a late outcome, and two rescue workers across a lease
/// hand-off. Each side effect happens exactly once. Widened-window controls and repeat-under-load: tasks.md 2.4.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RescueOutcomePostgresRaceTests : IClassFixture<RescuePostgresFixture>
{
    private const int Rounds = 15;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    private readonly RescuePostgresFixture _db;

    public RescueOutcomePostgresRaceTests(RescuePostgresFixture db) => _db = db;

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldDecideTheAttemptOnce_WhenTheObserverAndTheDeadlineSweepRace()
    {
        // Spec "The outcome and the deadline race".
        var database = await _db.CreateDatabaseAsync();
        using var observer = new OutcomeApplierRig(_db.StoreFor(database));
        using var sweep = new OutcomeApplierRig(_db.StoreFor(database));
        for (var round = 0; round < Rounds; round++)
        {
            var entry = await observer.SeedAttemptAsync();
            var failedBefore = Failed(observer, sweep);

            var (outcomeWon, deadlineWon) = await RaceAsync(
                () => WonAsync(observer, observer.Outcome(entry, RescueDialOutcomeClass.Busy, cause: 17)),
                () => DeadlineWonAsync(sweep, entry));

            (outcomeWon ^ deadlineWon).Should().BeTrue($"exactly one processor decides the attempt (round {round})");
            (Failed(observer, sweep) - failedBefore).Should().Be(1, $"exactly one failed audit for the attempt (round {round})");
            var original = (await observer.OriginalAsync(entry))!;
            original.Metadata.Should().NotContainKeys(CallbackRescueKeys.DialRecord);
            if (outcomeWon)
                original.Metadata.Should().ContainKey(CallbackRescueKeys.NextAttemptAt).And.NotContainKey(CallbackRescueKeys.CallbackStuck);
            else
                original.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true").And.NotContainKey(CallbackRescueKeys.NextAttemptAt);
            (await observer.RowAsync(entry)).Should().BeNull($"the observed failure removes the row won or lost (round {round})");
        }

        sweep.AuditsOf("conversation.callback.escalated").Count.Should().Be(sweep.AuditsOf("conversation.callback.failed").Count);
    }

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldScheduleTheNextCallOnce_WhenTheSameOriginateResponseIsAppliedTwice()
    {
        var database = await _db.CreateDatabaseAsync();
        using var first = new OutcomeApplierRig(_db.StoreFor(database));
        using var second = new OutcomeApplierRig(_db.StoreFor(database));
        for (var round = 0; round < Rounds; round++)
        {
            var entry = await first.SeedAttemptAsync();
            var failedBefore = Failed(first, second);

            var (a, b) = await RaceAsync(
                () => WonAsync(first, first.Outcome(entry, RescueDialOutcomeClass.NoAnswer, cause: 19)),
                () => WonAsync(second, second.Outcome(entry, RescueDialOutcomeClass.NoAnswer, cause: 19)));

            (a ^ b).Should().BeTrue($"one OriginateResponse is applied once (round {round})");
            (Failed(first, second) - failedBefore).Should().Be(1, $"round {round}");
            (await first.OriginalAsync(entry))!.Metadata.Should().ContainKey(CallbackRescueKeys.NextAttemptAt)
                .And.Contain(CallbackRescueKeys.CallbackAttempts, "1");
            (await first.RowAsync(entry)).Should().BeNull();
        }
    }

    [Fact]
    public async Task ApplyDeadlineAsync_ShouldRemoveNothing_WhenTheAnsweredOutcomeWhoseCallThenEndedRacesTheSweep()
    {
        // Spec "A deadline that lost to an answered outcome removes nothing": the answered call's row is linked by the
        // outcome and saved Abandoned by the call's end; a sweep that classed no_outcome from an earlier read loses its
        // transition and must not remove that row.
        var database = await _db.CreateDatabaseAsync();
        using var sweep = new OutcomeApplierRig(_db.StoreFor(database));
        using var observer = new OutcomeApplierRig(_db.StoreFor(database));
        var bridgeStore = _db.StoreFor(database);
        for (var round = 0; round < Rounds; round++)
        {
            var entry = await observer.SeedAttemptAsync();
            var enqueuedBefore = Enqueued(observer, sweep);
            var failedBefore = Failed(observer, sweep);

            var (deadlineWon, answeredWon) = await RaceAsync(
                () => DeadlineWonAsync(sweep, entry),
                async () =>
                {
                    var won = await WonAsync(observer, observer.Outcome(entry, RescueDialOutcomeClass.Answered));
                    // The answered call ends before an agent takes it: the bridge's CallEnded saves the row Abandoned.
                    var row = await bridgeStore.FindByVoiceLinkedIdAsync(OutcomeApplierRig.Tenant, entry.ChannelId, CancellationToken.None);
                    if (row is not null)
                    {
                        row.TransitionTo(ConversationState.Abandoned, observer.Time.GetUtcNow());
                        await bridgeStore.SaveAsync(row, CancellationToken.None);
                    }

                    return won;
                });
            await sweep.PassRowSettleAsync();

            (deadlineWon ^ answeredWon).Should().BeTrue($"exactly one processor decides the attempt (round {round})");
            var enqueued = Enqueued(observer, sweep) - enqueuedBefore;
            var failed = Failed(observer, sweep) - failedBefore;
            (enqueued + failed).Should().Be(1, $"exactly one enqueued or failed audit for the attempt (round {round})");
            if (answeredWon)
            {
                failed.Should().Be(0, $"round {round}");
                var row = await observer.RowAsync(entry);
                row.Should().NotBeNull($"the answered call's rescue row survives a sweep that lost (round {round})");
                row!.VoiceLinkedId.Should().Be(entry.ChannelId);
                (await observer.OriginalAsync(entry))!.State.Should().Be(ConversationState.Resolved);
            }
        }
    }

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldChangeNothing_WhenALateOutcomeRacesTheSupervisorsReArm()
    {
        var database = await _db.CreateDatabaseAsync();
        using var supervisor = new OutcomeApplierRig(_db.StoreFor(database));
        using var observer = new OutcomeApplierRig(_db.StoreFor(database));
        for (var round = 0; round < Rounds; round++)
        {
            // The deadline escalated the attempt (its linked row is kept), then the re-arm and the late outcome race.
            var entry = await supervisor.SeedAttemptAsync(rowLinkedId: $"leg-{Guid.NewGuid():N}");
            (await DeadlineWonAsync(supervisor, entry)).Should().BeTrue();
            var auditsBefore = observer.AuditActions().Count;

            var (reArmed, outcomeWon) = await RaceAsync(
                () => supervisor.ReArmAsync(entry),
                () => WonAsync(observer, observer.Outcome(entry, RescueDialOutcomeClass.Busy, cause: 17)));

            reArmed.Should().BeTrue($"the re-arm moves the stuck original back to pending (round {round})");
            outcomeWon.Should().BeFalse($"the escalation cleared the attempt, so a late outcome loses (round {round})");
            observer.AuditActions().Should().HaveCount(auditsBefore, $"round {round}");
            var original = (await supervisor.OriginalAsync(entry))!;
            original.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true")
                .And.NotContainKey(CallbackRescueKeys.CallbackStuck).And.NotContainKey(CallbackRescueKeys.NextAttemptAt)
                .And.NotContainKeys(CallbackRescueKeys.DialRecord);
        }
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldPlaceOneCall_WhenTwoWorkersSweepTheSameOriginalAcrossALeaseHandOff()
    {
        // Spec "A rescue sweep that lost its lease changes nothing": two replicas, each with its own store, the old leader
        // still sweeping from its read while the new one records the attempt.
        for (var round = 0; round < 5; round++)
        {
            var database = await _db.CreateDatabaseAsync();
            var queue = EntityId.New();
            using var oldLeader = new RescueReplayRig(_db.StoreFor(database), queueId: queue);
            using var newLeader = new RescueReplayRig(_db.StoreFor(database), queueId: queue);
            var original = await oldLeader.SeedDroppedOriginalAsync();
            oldLeader.Time.Advance(Grace);
            newLeader.Time.Advance(Grace);

            await RaceAsync(
                async () => { await oldLeader.Worker.SweepOnceAsync(CancellationToken.None); return true; },
                async () => { await newLeader.Worker.SweepOnceAsync(CancellationToken.None); return true; });
            await oldLeader.SettleAsync();
            await newLeader.SettleAsync();

            (oldLeader.Dials.Count + newLeader.Dials.Count).Should().Be(1, $"only one call is placed (round {round})");
            var stored = (await oldLeader.GetAsync(original))!;
            stored.Metadata.Should().Contain(CallbackRescueKeys.CallbackAttempts, "1")
                .And.Contain(CallbackRescueKeys.CallbackRescueTaken, "true");
            (await oldLeader.RescueRowsAsync()).Should().ContainSingle($"one rescue row for the one call (round {round})");
        }
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldPlaceOnlyTheNewerRescue_WhenTwoSweepsEvaluateTwoDropsOfOneContactConcurrently()
    {
        // rescue-callback-follow-ups task 2.1 (design D2): each sweep starts with a different original, so the older one's
        // check and the newer one's overlap. The order is one-directional: only the older rescue is cancelled, in the race when
        // its check reads the newer drop taken, else by the next sweep (verify P3-5: an untaken newer drop only defers).
        for (var round = 0; round < 5; round++)
        {
            var database = await _db.CreateDatabaseAsync();
            var queue = EntityId.New();
            var olderFirst = new ProbeConversationStore(_db.StoreFor(database), detached: false);
            var newerFirst = new ProbeConversationStore(_db.StoreFor(database), detached: false);
            using var first = new RescueReplayRig(olderFirst, queueId: queue);
            using var second = new RescueReplayRig(newerFirst, queueId: queue);
            var contact = EntityId.New();
            var now = first.Time.GetUtcNow();
            var older = await first.SeedDroppedOriginalAsync(contact, droppedAt: now - TimeSpan.FromMinutes(2));
            var newer = await first.SeedDroppedOriginalAsync(contact, droppedAt: now, createdAt: now - TimeSpan.FromMinutes(1));
            olderFirst.EvaluateFirst = older;
            newerFirst.EvaluateFirst = newer;
            first.Time.Advance(Grace);
            second.Time.Advance(Grace);

            await RaceAsync(
                async () => { await first.Worker.SweepOnceAsync(CancellationToken.None); return true; },
                async () => { await second.Worker.SweepOnceAsync(CancellationToken.None); return true; });
            await first.SettleAsync();
            await second.SettleAsync();
            await first.RunAsync(RescueReplayRig.SweepInterval);

            (first.Dials.Count + second.Dials.Count).Should().Be(1, $"only the newer drop's rescue call is placed (round {round})");
            string[] cancelled =
            [
                .. first.AuditsOf("conversation.callback.cancelled").Concat(second.AuditsOf("conversation.callback.cancelled"))
                    .Select(a => $"{a["reason"]} by {a["other_conversation"]}"),
            ];
            cancelled.Should().Equal([$"superseded by {newer.Value}"], $"only the older rescue is cancelled (round {round})");
            (await first.GetAsync(older))!.State.Should().Be(ConversationState.Resolved);
            (await first.GetAsync(newer))!.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true")
                .And.Contain(CallbackRescueKeys.CallbackAttempts, "1").And.ContainKey(CallbackRescueKeys.DialState);
        }
    }

    private static int Failed(params OutcomeApplierRig[] rigs) => rigs.Sum(r => r.AuditsOf("conversation.callback.failed").Count);

    private static int Enqueued(params OutcomeApplierRig[] rigs) => rigs.Sum(r => r.AuditsOf("conversation.callback.enqueued").Count);

    /// <summary>Applies an observed outcome through <paramref name="rig"/>'s applier; returns whether its transition won.</summary>
    private static async Task<bool> WonAsync(OutcomeApplierRig rig, Verbara.Platform.Api.Services.RescueDialOutcome outcome) =>
        await rig.Applier.ApplyOutcomeAsync(outcome, CancellationToken.None) == RescueOutcomeStep.Won;

    /// <summary>Applies the deadline rule through <paramref name="rig"/>'s applier; returns whether its transition won.</summary>
    private static async Task<bool> DeadlineWonAsync(OutcomeApplierRig rig, RescueDialEntry entry) =>
        await rig.Applier.ApplyDeadlineAsync(entry, CancellationToken.None) == RescueOutcomeStep.Won;

    /// <summary>Starts both on the thread pool behind one gate and returns both results.</summary>
    internal static async Task<(bool First, bool Second)> RaceAsync(Func<Task<bool>> first, Func<Task<bool>> second)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Task.Run(async () => { await start.Task; return await first(); });
        var b = Task.Run(async () => { await start.Task; return await second(); });
        start.SetResult();
        return (await a, await b);
    }
}
