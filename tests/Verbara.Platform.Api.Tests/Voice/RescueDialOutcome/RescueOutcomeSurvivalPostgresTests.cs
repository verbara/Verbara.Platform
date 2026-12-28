using System.Globalization;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 2.2 (design D4, D6), over Postgres, where every read loads its own entities: the
/// re-delivery of an observed outcome against the deadline sweep, on one replica and across a lease move between two
/// replicas with a registry each. Each attempt is decided once. The races start both sides together; their widened-window
/// controls and the repeat-under-load count are recorded in the change's evidence.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RescueOutcomeSurvivalPostgresTests(RescuePostgresFixture db) : IClassFixture<RescuePostgresFixture>
{
    private const int Rounds = 5;
    private const string Failed = "conversation.callback.failed";
    private const string Escalated = "conversation.callback.escalated";

    // A dial leaves at a sweep: its deadline is 62 s later. An outcome observed at 51 s is delivered again at 52, 55 and 65 s.
    private static readonly TimeSpan ObservedAt = TimeSpan.FromSeconds(51);
    private static readonly TimeSpan JustBeforeTheLastRedelivery = TimeSpan.FromSeconds(64);
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task Outcome_ShouldAuditFailedOnce_WhenTheLastRedeliveryRacesTheDeadlineSweep()
    {
        for (var round = 0; round < Rounds; round++)
        {
            using var call = await DialedRescue.CreateAsync(db.StoreFor(await db.CreateDatabaseAsync()));
            var recovers = call.Entry.StartedAt + JustBeforeTheLastRedelivery;
            call.Store.BeforeRescueStep = () => ThrowBefore(recovers, call.Rig.Time);
            await call.Rig.RunAsync(ObservedAt);
            await call.ReplayBusyAsync();
            await call.Rig.RunAsync(JustBeforeTheLastRedelivery - ObservedAt);
            call.Rig.AuditsOf(Failed).Should().BeEmpty();

            await RaceTheLastRedeliveryAsync(call.Rig, call.Rig);

            call.Rig.AuditsOf(Failed).Should().ContainSingle($"exactly one failed audit for the attempt (round {round})")
                .Which.Should().Contain("outcome_class", "busy");
            call.Rig.AuditsOf(Escalated).Should().BeEmpty();
            (await call.OriginalAsync()).Metadata.Should().ContainKey(CallbackRescueKeys.NextAttemptAt)
                .And.NotContainKeys(CallbackRescueKeys.DialRecord);
            (await call.RowAsync()).Should().BeNull();
            call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Outcome_ShouldScheduleTheSecondCall_WhenPostgresEndsTheSessionThatWritesTheBusy()
    {
        // Premise P8 on a real server (audit round 8): a write whose session Postgres ends throws and commits nothing, so the
        // outcome stays decided and its re-delivery applies it. The other tests of this change throw from a store double.
        var database = await db.CreateDatabaseAsync();
        using var call = await DialedRescue.CreateAsync(db.StoreFor(database));
        await using var holder = await db.OpenAsync(database);
        await using var admin = await db.OpenAsync(database);
        await using var hold = await holder.BeginTransactionAsync();
        await ExecuteAsync(holder, $"SELECT 1 FROM conversations WHERE conversation_id = '{call.Entry.OriginalId.Value}' FOR UPDATE");

        var delivery = Task.Run(call.ReplayBusyAsync);        // its UPDATE waits for the row the holder locked
        long ended = 0;
        using (var hang = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            while (ended == 0)
            {
                hang.Token.ThrowIfCancellationRequested();
                ended = await ExecuteAsync(admin,
                    "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity " +
                    "WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE 'UPDATE conversations%'");
            }
        }

        await delivery;
        await hold.RollbackAsync();
        ended.Should().Be(1);
        await call.AssertStillInFlightAsync("Postgres committed nothing");

        await call.Rig.RunAsync(OneSecond);                   // the first re-delivery

        call.Rig.AuditsOf(Failed).Should().ContainSingle().Which.Should().Contain("outcome_class", "busy");
        call.Rig.AuditsOf(Escalated).Should().BeEmpty();
        (await call.OriginalAsync()).Metadata.Should().ContainKey(CallbackRescueKeys.NextAttemptAt);
        (await call.RowAsync()).Should().BeNull();
    }

    private static async Task<long> ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task Outcome_ShouldLinkAndResolveOnce_WhenTheRedeliveryOfAnAnswerRacesTheDeadlineSweep()
    {
        for (var round = 0; round < Rounds; round++)
        {
            using var call = await DialedRescue.CreateAsync(db.StoreFor(await db.CreateDatabaseAsync()));
            await call.Rig.RunAsync(JustBeforeTheLastRedelivery);   // here the first re-delivery, 1 s after the answer
            var throws = 1;
            call.Store.BeforeRescueLink = () =>
            {
                if (Interlocked.Exchange(ref throws, 0) == 1)
                    throw RescueOutcomeSurvivalTests.Blip();
            };
            await call.ReplayAnswerAsync();
            await call.AssertStillInFlightAsync("the first link threw");

            await RaceTheLastRedeliveryAsync(call.Rig, call.Rig);

            await call.AssertAnsweredOnceAsync($"one link and one winning transition (round {round})");
            call.Rig.Observer.IsTracking(call.Entry.ActionId).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Deadline_ShouldApplyExactlyOneOutcome_WhenTheHoldersLastReDeliveryOverlapsTheNewLeadersDeadline()
    {
        for (var round = 0; round < Rounds; round++)
        {
            using var pair = await TwoReplicas.CreateAsync(db);
            var recovers = pair.Entry.StartedAt + JustBeforeTheLastRedelivery;
            pair.StoreOfA.BeforeRescueStep = () => ThrowBefore(recovers, pair.Time);
            await pair.RunAsync(ObservedAt);
            await pair.ObserveBusyOnAAsync();
            pair.LeaseTo(pair.B);
            await pair.RunAsync(JustBeforeTheLastRedelivery - ObservedAt);

            await RaceTheLastRedeliveryAsync(pair.A, pair.B);

            var failed = pair.AuditsOf(Failed).Should().ContainSingle($"exactly one replica decides the attempt (round {round})").Subject;
            var original = await pair.OriginalAsync();
            original.Metadata.Should().NotContainKeys(CallbackRescueKeys.DialRecord);
            if (failed["outcome_class"] == "busy")
            {
                pair.AuditsOf(Escalated).Should().BeEmpty();
                original.Metadata.Should().ContainKey(CallbackRescueKeys.NextAttemptAt).And.NotContainKey(CallbackRescueKeys.CallbackStuck);
            }
            else
            {
                failed.Should().Contain("outcome_class", "no_outcome");
                pair.AuditsOf(Escalated).Should().ContainSingle().Which.Should().Contain("reason", "no_outcome");
                original.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true").And.NotContainKey(CallbackRescueKeys.NextAttemptAt);
            }
        }
    }

    [Fact]
    public async Task Deadline_ShouldApplyTheDeadlineRule_WhenTheSweepLeaseMovedAwayFromTheReplicaHoldingADecidedBusy()
    {
        // The documented residual of design D4 (audit round 2, F2). The control first: the lease stays, so the replica that
        // observed busy applies it. Were the two registries one, the moved lease would end the same way.
        using (var kept = await HoldABusyOnAAsync())
        {
            await kept.RunToAsync(TimeSpan.FromSeconds(65));

            kept.AuditsOf(Failed).Should().ContainSingle().Which.Should().Contain("outcome_class", "busy");
            kept.AuditsOf(Escalated).Should().BeEmpty();
            await kept.RunAsync(TimeSpan.FromSeconds(65));
            kept.A.Dials.Should().HaveCount(2, "a busy line is called a second time");
        }

        using var pair = await HoldABusyOnAAsync();
        pair.LeaseTo(pair.B);
        await pair.RunToAsync(TimeSpan.FromSeconds(65));

        AssertDecidedByTheDeadlineRule();
        pair.B.AuditsOf(Failed).Should().ContainSingle("the new leader decided it");

        // The lease returns inside the stale bound (122 s): the original is stuck, so A has nothing to apply.
        var stepsOfA = 0;
        pair.StoreOfA.BeforeRescueStep = () => stepsOfA++;
        var stuck = await pair.OriginalAsync();
        pair.LeaseTo(pair.A);
        await pair.RunToAsync(TimeSpan.FromSeconds(75));

        stepsOfA.Should().Be(0, "A attempts no transition");
        (await pair.OriginalAsync()).Should().BeEquivalentTo(stuck);
        AssertDecidedByTheDeadlineRule();
        pair.A.Observer.IsTracking(pair.Entry.ActionId).Should().BeTrue("only a registration past the bound drops A's entry");

        await pair.RunToAsync(TimeSpan.FromSeconds(125));
        pair.A.Observer.IsTracking(pair.Entry.ActionId).Should().BeTrue();
        var now = pair.Time.GetUtcNow();
        pair.A.Observer.Register(pair.Entry with
        {
            ActionId = "rescue-another",
            ChannelId = "rescue-another",
            StartedAt = now,
            Deadline = RescueDialEntry.DeadlineFor(now, pair.A.Rescue.OutcomeMargin),
        }).Should().BeTrue();
        pair.A.Observer.IsTracking(pair.Entry.ActionId).Should().BeFalse();
        AssertDecidedByTheDeadlineRule();

        void AssertDecidedByTheDeadlineRule()
        {
            pair.AuditsOf(Failed).Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
            pair.AuditsOf(Escalated).Should().ContainSingle().Which.Should().Contain("reason", "no_outcome");
            (pair.A.Dials.Count + pair.B.Dials.Count).Should().Be(1, "no second call is placed");
        }
    }

    /// <summary>A observed busy, all its deliveries failed (the last at 14 s), and its store works again.</summary>
    private async Task<TwoReplicas> HoldABusyOnAAsync()
    {
        var pair = await TwoReplicas.CreateAsync(db);
        pair.StoreOfA.BeforeRescueStep = static () => throw RescueOutcomeSurvivalTests.Blip();
        await pair.ObserveBusyOnAAsync();
        await pair.RunToAsync(TimeSpan.FromSeconds(20));
        pair.StoreOfA.BeforeRescueStep = null;
        pair.AuditsOf(Failed).Should().BeEmpty();
        pair.A.Observer.IsTracking(pair.Entry.ActionId).Should().BeTrue();
        return pair;
    }

    private static void ThrowBefore(DateTimeOffset recovers, FakeTimeProvider time)
    {
        if (time.GetUtcNow() < recovers)
            throw RescueOutcomeSurvivalTests.Blip();
    }

    /// <summary>
    /// The clock is past the deadline and 1 s before the holder's next re-delivery: moving it starts that delivery on the
    /// thread pool, while the leader's sweep starts on another thread.
    /// </summary>
    private static async Task RaceTheLastRedeliveryAsync(RescueReplayRig holder, RescueReplayRig leader)
    {
        await RescueOutcomePostgresRaceTests.RaceAsync(
            async () => { holder.Time.Advance(OneSecond); await holder.Observer.WhenIdleAsync(); return true; },
            async () => { await leader.Worker.SweepOnceAsync(CancellationToken.None); return true; });
        await holder.SettleAsync();
        await leader.SettleAsync();
    }

    /// <summary>
    /// Two replicas as two processes have them: a worker, an applier and an outcome registry each, over a store of their own
    /// on one database, one clock, and a lease the test moves. A holds it first and has just placed the first rescue call.
    /// Neither holds a session of the call, and Asterisk knows no channel of it.
    /// </summary>
    private sealed class TwoReplicas : IDisposable
    {
        private readonly EntityId _originalId;

        private TwoReplicas(ProbeConversationStore storeOfA, RescueReplayRig a, RescueReplayRig b, EntityId originalId, RescueDialEntry entry) =>
            (StoreOfA, A, B, _originalId, Entry) = (storeOfA, a, b, originalId, entry);

        public ProbeConversationStore StoreOfA { get; }

        public RescueReplayRig A { get; }

        public RescueReplayRig B { get; }

        public RescueDialEntry Entry { get; }

        public FakeTimeProvider Time => A.Time;

        public static async Task<TwoReplicas> CreateAsync(RescuePostgresFixture db)
        {
            var database = await db.CreateDatabaseAsync();
            var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-21T04:00:00Z", CultureInfo.InvariantCulture));
            var queue = EntityId.New();
            var storeOfA = new ProbeConversationStore(db.StoreFor(database), detached: false);
            var a = new RescueReplayRig(storeOfA, queueId: queue, time: time, callSessions: Substitute.For<ICallSessionManager>());
            var b = new RescueReplayRig(db.StoreFor(database), queueId: queue, time: time, callSessions: Substitute.For<ICallSessionManager>());
            b.Leader.IsLeader.Returns(false);
            var originalId = await a.SeedDroppedOriginalAsync();
            await a.RunAsync(TimeSpan.FromSeconds(25));
            a.Dials.Should().ContainSingle("the first call goes out once the grace has passed");
            var entry = RescueDialEntry.FromRecord(a.Tenant, originalId, (await a.GetAsync(originalId))!.Metadata)!;
            return new TwoReplicas(storeOfA, a, b, originalId, entry);
        }

        public Task ObserveBusyOnAAsync() => A.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"), dial: 0);

        public void LeaseTo(RescueReplayRig leader)
        {
            A.Leader.IsLeader.Returns(ReferenceEquals(leader, A));
            B.Leader.IsLeader.Returns(ReferenceEquals(leader, B));
        }

        /// <summary>Moves the shared clock; both workers sweep every 5 s, and only the leader's sweep acts.</summary>
        public Task RunAsync(TimeSpan duration) => A.RunAsync(duration, async () =>
        {
            await B.SettleAsync();
            if (Time.GetUtcNow().ToUnixTimeSeconds() % (long)RescueReplayRig.SweepInterval.TotalSeconds == 0)
                await B.Worker.SweepOnceAsync(CancellationToken.None);
            await B.SettleAsync();
        });

        public Task RunToAsync(TimeSpan sinceTheDial) => RunAsync(Entry.StartedAt + sinceTheDial - Time.GetUtcNow());

        public async Task<Conversation> OriginalAsync() => (await B.GetAsync(_originalId))!;

        public IReadOnlyList<IReadOnlyDictionary<string, string>> AuditsOf(string action) => [.. A.AuditsOf(action), .. B.AuditsOf(action)];

        public void Dispose()
        {
            A.Dispose();
            B.Dispose();
        }
    }
}
