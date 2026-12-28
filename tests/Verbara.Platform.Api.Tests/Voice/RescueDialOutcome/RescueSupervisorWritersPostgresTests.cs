using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// The conversation-ownership host (real JWTs, role-template permissions) with its conversation store on a Postgres
/// database of <see cref="RescuePostgresFixture"/>, behind a <see cref="ProbeConversationStore"/> so a test can run a
/// competing writer right after the endpoint read the row (and before it writes). Every other store stays in memory.
/// </summary>
internal sealed class PostgresConversationApiFactory(IConversationStore postgres) : ConversationOwnershipApiFactory
{
    /// <summary>The store wrapper the host resolves as <see cref="IConversationStore"/>.</summary>
    public ProbeConversationStore Probe { get; } = new(postgres, detached: false);

    /// <inheritdoc />
    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);
        services.RemoveAll<IConversationStore>();
        services.AddSingleton<IConversationStore>(Probe);
    }

    /// <summary>
    /// Runs <paramref name="competingWriter"/> once, synchronously, the first time the host reads
    /// <paramref name="conversationId"/>: after the endpoint loaded its copy and before it writes anything.
    /// </summary>
    public void AfterTheFirstRead(EntityId conversationId, Func<Task> competingWriter)
    {
        var fired = 0;
        Probe.OnRead(conversationId, (_, _) =>
        {
            if (Interlocked.Exchange(ref fired, 1) == 0)
                competingWriter().GetAwaiter().GetResult();
        });
    }
}

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.6 (design D11; spec "One processor applies each rescue step", "A
/// stuck rescue stays with the supervisor"; spec audit round 3, F1), over the real <c>Program.cs</c> pipeline on
/// Postgres, where every read builds its own copy of the row:
/// <list type="bullet">
/// <item>the supervisor re-arm (<c>POST /supervisor/conversations/{id}/retry-callback</c>) is one transition from stuck
/// to pending; a re-arm whose original stopped being stuck after its read (a concurrent re-arm or a human close won)
/// changes nothing;</item>
/// <item>the supervisor reassign (<c>POST /supervisor/conversations/{id}/reassign</c>), a whole-row writer outside the
/// rescue, never writes its stale copy over a rescue attempt recorded after its read, so no second call is placed.</item>
/// </list>
/// The competing writer runs through its own store (its own data source), as another pod does. Widened-window
/// red/green (the pre-2.6 whole-row saves) and the repeat-under-load result: tasks.md 2.6.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RescueSupervisorWritersPostgresTests : IClassFixture<RescuePostgresFixture>
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    private readonly RescuePostgresFixture _db;

    public RescueSupervisorWritersPostgresTests(RescuePostgresFixture db) => _db = db;

    private static string RetryCallbackRoute(EntityId id) => $"/api/v1/supervisor/conversations/{id.Value}/retry-callback";

    private static string ReassignRoute(EntityId id) => $"/api/v1/supervisor/conversations/{id.Value}/reassign";

    /// <summary>A stuck original as the rescue escalates it: taken, attempts spent, marker and in-flight record gone.</summary>
    private static Conversation SeedStuckOriginal(PostgresConversationApiFactory host, string evalSince = "2026-12-21T04:00:00.0000000+00:00") =>
        host.SeedConversation(
            ConversationOwner.ForAgent(EntityId.New()),
            ConversationState.WrapUp,
            new Dictionary<string, string>
            {
                ["agentLegAbnormal"] = "true",
                ["callbackNumber"] = "+15550100",
                [CallbackRescueKeys.CallbackRescueTaken] = "true",
                [CallbackRescueKeys.CallbackAttempts] = "3",
                [CallbackRescueKeys.EvalSince] = evalSince,
                [CallbackRescueKeys.CallbackStuck] = "true",
            },
            ChannelType.Voice);

    private static int RetryRequestedAudits(PostgresConversationApiFactory host, EntityId id) =>
        host.AuditOf(id).Count(a => a.Action == "conversation.callback.retry_requested");

    [Fact]
    public async Task RetryCallback_ShouldMoveTheStuckOriginalBackToPendingWithAFreshRescue_WhenItIsStillStuck()
    {
        await using var host = new PostgresConversationApiFactory(_db.StoreFor(await _db.CreateDatabaseAsync()));
        var original = SeedStuckOriginal(host);
        using var client = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));
        var before = DateTimeOffset.UtcNow;

        var response = await client.PostAsJsonAsync(RetryCallbackRoute(original.ConversationId), new { });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        var stored = host.Load(original.ConversationId)!;
        stored.State.Should().Be(ConversationState.WrapUp);
        stored.Metadata.Should().Contain(CallbackRescueKeys.PendingCallbackEval, "true")
            .And.Contain(CallbackRescueKeys.CallbackAttempts, "0", "a re-armed rescue gets a fresh cap")
            .And.Contain(CallbackRescueKeys.CallbackRescueTaken, "true", "a re-armed original stays rescue-owned (design D10)")
            .And.Contain(CallbackRescueKeys.DroppedAt, "2026-12-21T04:00:00.0000000+00:00", "the drop is not the re-arm")
            .And.Contain("callbackNumber", "+15550100", "the re-arm patches only the rescue keys")
            .And.NotContainKey(CallbackRescueKeys.CallbackStuck)
            .And.NotContainKey(CallbackRescueKeys.NextAttemptAt)
            .And.NotContainKeys(CallbackRescueKeys.DialRecord);
        DateTimeOffset.Parse(stored.Metadata[CallbackRescueKeys.EvalSince], CultureInfo.InvariantCulture)
            .Should().BeOnOrAfter(before, "the re-armed call falls due at the re-arm + the grace");
        RetryRequestedAudits(host, original.ConversationId).Should().Be(1);
    }

    [Fact]
    public async Task RetryCallback_ShouldCountTheReArmAsTheDrop_WhenTheOriginalRecordsNoDropInstant()
    {
        await using var host = new PostgresConversationApiFactory(_db.StoreFor(await _db.CreateDatabaseAsync()));
        var original = SeedStuckOriginal(host, evalSince: "");
        using var client = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));

        var response = await client.PostAsJsonAsync(RetryCallbackRoute(original.ConversationId), new { });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        var stored = host.Load(original.ConversationId)!.Metadata;
        stored[CallbackRescueKeys.DroppedAt].Should().Be(stored[CallbackRescueKeys.EvalSince], "the re-arm is the only instant known");
    }

    [Fact]
    public async Task RetryCallback_ShouldRefuseAndChangeNothing_WhenAConcurrentReArmWonAfterTheRead()
    {
        var database = await _db.CreateDatabaseAsync();
        await using var host = new PostgresConversationApiFactory(_db.StoreFor(database));
        var other = _db.StoreFor(database);
        var original = SeedStuckOriginal(host);
        var otherReArmAt = DateTimeOffset.Parse("2026-12-22T09:00:00Z", CultureInfo.InvariantCulture);
        var otherWon = false;
        host.AfterTheFirstRead(original.ConversationId, async () =>
        {
            var loaded = (await other.GetByIdAsync(ConversationOwnershipApiFactory.Tenant, original.ConversationId, CancellationToken.None))!;
            otherWon = await CallbackRescueReArm.TryReArmAsync(other, loaded, otherReArmAt, NullLogger.Instance, CancellationToken.None);
        });
        using var client = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));

        var response = await client.PostAsJsonAsync(RetryCallbackRoute(original.ConversationId), new { });

        otherWon.Should().BeTrue("the other supervisor's re-arm ran between this request's read and its write");
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        var stored = host.Load(original.ConversationId)!;
        stored.Metadata.Should().Contain(CallbackRescueKeys.EvalSince, otherReArmAt.ToString("O", CultureInfo.InvariantCulture),
            "the rescue window is the winner's, not restarted by the loser")
            .And.Contain(CallbackRescueKeys.PendingCallbackEval, "true");
        RetryRequestedAudits(host, original.ConversationId).Should().Be(0, "only a won re-arm records its audit");
    }

    [Fact]
    public async Task RetryCallback_ShouldRefuseAndLeaveTheOriginalClosed_WhenAHumanCloseWonAfterTheRead()
    {
        var database = await _db.CreateDatabaseAsync();
        await using var host = new PostgresConversationApiFactory(_db.StoreFor(database));
        var other = _db.StoreFor(database);
        var original = SeedStuckOriginal(host);
        var closed = false;
        host.AfterTheFirstRead(original.ConversationId, async () =>
            closed = await other.TryConditionalCloseWrapUpAsync(
                ConversationOwnershipApiFactory.Tenant, original.ConversationId, DateTimeOffset.UtcNow, CancellationToken.None));
        using var client = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));

        var response = await client.PostAsJsonAsync(RetryCallbackRoute(original.ConversationId), new { });

        closed.Should().BeTrue("the human close ran between this request's read and its write");
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        var stored = host.Load(original.ConversationId)!;
        stored.State.Should().Be(ConversationState.Closed, "the re-arm never writes a closed original back to WrapUp");
        stored.Metadata.Should().NotContainKey(CallbackRescueKeys.PendingCallbackEval);
        RetryRequestedAudits(host, original.ConversationId).Should().Be(0);
    }

    [Fact]
    public async Task ReassignConversation_ShouldKeepTheRescueAttemptAndPlaceNoSecondCall_WhenTheRescueRecordsAnAttemptAfterTheRead()
    {
        // Spec audit round 3, F1: the reassign loads a pending voice original, the rescue persists and sends its first
        // call, then the reassign resumes. The switchboard refuses a WrapUp row either way; the attempt must survive.
        var database = await _db.CreateDatabaseAsync();
        await using var host = new PostgresConversationApiFactory(_db.StoreFor(database));
        using var rescue = new RescueReplayRig(_db.StoreFor(database), tenant: ConversationOwnershipApiFactory.Tenant.Value);
        var original = await rescue.SeedDroppedOriginalAsync();
        rescue.Time.Advance(Grace);
        host.AfterTheFirstRead(original, async () =>
        {
            await rescue.Worker.SweepOnceAsync(CancellationToken.None);
            await rescue.SettleAsync();
        });
        var queue = host.SeedQueue();
        using var client = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));

        var response = await client.PostAsJsonAsync(ReassignRoute(original), new { targetQueueId = queue.QueueId.Value });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a WrapUp conversation is never transferred");
        rescue.Dials.Should().ContainSingle("the rescue's first call was sent while the reassign held its copy");
        var stored = (await rescue.GetAsync(original))!;
        stored.State.Should().Be(ConversationState.WrapUp);
        stored.Metadata.Should().Contain(CallbackRescueKeys.CallbackAttempts, "1", "the recorded attempt survives the reassign")
            .And.Contain(CallbackRescueKeys.CallbackRescueTaken, "true")
            .And.ContainKey(CallbackRescueKeys.DialActionId)
            .And.ContainKey(CallbackRescueKeys.DialState);

        // The next sweeps, before the attempt's outcome deadline, see the attempt in flight and place nothing.
        rescue.Time.Advance(RescueReplayRig.SweepInterval);
        await rescue.Worker.SweepOnceAsync(CancellationToken.None);
        await rescue.SettleAsync();
        rescue.Dials.Should().ContainSingle("no second call while the first is outstanding");
    }

    [Fact]
    public async Task ReassignConversation_ShouldRefuseWithTheSwitchboardsAnswerAndSaveNothing_WhenTheConversationIsInWrapUp()
    {
        var database = await _db.CreateDatabaseAsync();
        await using var host = new PostgresConversationApiFactory(_db.StoreFor(database));
        var original = host.SeedConversation(
            ConversationOwner.ForAgent(EntityId.New()), ConversationState.WrapUp,
            new Dictionary<string, string> { ["failoverStuck"] = "true", [CallbackRescueKeys.PendingCallbackEval] = "true" },
            ChannelType.Voice);
        var queue = host.SeedQueue();
        using var client = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));

        var response = await client.PostAsJsonAsync(ReassignRoute(original.ConversationId), new { targetQueueId = queue.QueueId.Value });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Cannot transition from WrapUp to Queued.");
        host.Load(original.ConversationId)!.Metadata.Should().Contain("failoverStuck", "true", "a refused reassign saves nothing");
    }
}
