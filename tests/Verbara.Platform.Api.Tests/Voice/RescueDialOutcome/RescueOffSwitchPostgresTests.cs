using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Api.Tests.Sse;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.InMemory;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follow-ups task 2.5 (design D8; spec "Switching the rescue off never discards an escalation"), over
/// Postgres, where every read loads its own entities: the supervisor's re-arm runs in the host, whose config still says the
/// rescue is on (it is cached for 60 s), and the sweep in a worker that already reads it as off. The widened-window control
/// and the repeat-under-load count are recorded in the change's evidence.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RescueOffSwitchPostgresTests(RescuePostgresFixture db) : IClassFixture<RescuePostgresFixture>
{
    private const int Rounds = 5;
    private const string Escalated = "conversation.callback.escalated";
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    /// <summary>
    /// A stuck original: as this image escalates it (taken, with its drop instant), or as <c>v2.45.0</c> left it, before
    /// either key existed.
    /// </summary>
    private static Conversation SeedStuck(PostgresConversationApiFactory host, EntityId owner, bool leftByV2450)
    {
        const string droppedAt = "2026-12-21T04:00:00.0000000+00:00";
        var metadata = new Dictionary<string, string>
        {
            [CallbackRescueKeys.AgentLegAbnormal] = leftByV2450 ? "false" : "true",
            ["callbackNumber"] = RescueReplayRig.CustomerNumber,
            ["originQueueId"] = s_queue.Value,
            [CallbackRescueKeys.CallbackAttempts] = "3",
            [CallbackRescueKeys.EvalSince] = droppedAt,
            [CallbackRescueKeys.CallbackStuck] = "true",
        };
        if (!leftByV2450)
        {
            metadata[CallbackRescueKeys.CallbackRescueTaken] = "true";
            metadata[CallbackRescueKeys.DroppedAt] = droppedAt;
        }

        return host.SeedConversation(ConversationOwner.ForAgent(owner), ConversationState.WrapUp, metadata, ChannelType.Voice);
    }

    private static readonly EntityId s_queue = EntityId.New();

    private static string RetryCallbackRoute(EntityId id) => $"/api/v1/supervisor/conversations/{id.Value}/retry-callback";

    private static async Task<IReadOnlyList<string>> StuckViewAsync(HttpClient client)
    {
        using var body = JsonDocument.Parse(await client.GetStringAsync("/api/v1/supervisor/conversations/stuck"));
        return [.. body.RootElement.EnumerateArray().Select(c => c.GetProperty("conversationId").GetString()!)];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryCallback_ShouldEndStuckWithOneRescueDisabled_WhenTheTenantIsSwitchedOffWhileTheReArmRuns(bool leftByV2450)
    {
        var database = await db.CreateDatabaseAsync();
        await using var host = new PostgresConversationApiFactory(db.StoreFor(database));
        using var client = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));
        for (var round = 0; round < Rounds; round++)
        {
            using var rescue = new RescueReplayRig(
                db.StoreFor(database), tenant: ConversationOwnershipApiFactory.Tenant.Value, queueId: s_queue);
            var original = SeedStuck(host, EntityId.New(), leftByV2450).ConversationId;
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Probe.OnRead(original, (_, _) => read.TrySetResult());

            var request = client.PostAsJsonAsync(RetryCallbackRoute(original), new { });
            await read.Task.WaitAsync(TimeSpan.FromSeconds(30));
            rescue.AuthConfig.SeedVoiceCallbackGraceSeconds(rescue.Tenant.Value, 0);
            await rescue.Worker.SweepOnceAsync(CancellationToken.None);
            // No fence here: the sweep above ran before the re-arm's write (a no-op) or after it (it escalated already).
            var sweptBeforeTheReArm = rescue.AuditsOf(Escalated).Count == 0;
            var response = await request;
            await rescue.Worker.SweepOnceAsync(CancellationToken.None);
            await rescue.SettleAsync();

            response.StatusCode.Should().Be(HttpStatusCode.NoContent, "the host's config still says the rescue is on");
            var stored = (await rescue.GetAsync(original))!;
            stored.State.Should().Be(ConversationState.WrapUp);
            stored.Metadata.Keys.Should().Contain(
                CallbackRescueKeys.CallbackStuck,
                $"a re-armed original is never cleared silently (round {round}, first sweep before the re-arm: {sweptBeforeTheReArm})");
            stored.Metadata.Should().NotContainKey(CallbackRescueKeys.PendingCallbackEval);
            rescue.AuditsOf(Escalated).Should().ContainSingle().Which.Should().Contain("reason", "rescue_disabled");
            rescue.Dials.Should().BeEmpty();
            (await StuckViewAsync(client)).Should().Contain(original.Value);
        }
    }

    [Fact]
    public async Task RetryCallback_ShouldLeadToACall_WhenTheTenantIsOnAndTheAgentOfAnOriginalLeftByV2450IsBackOnline()
    {
        var database = await db.CreateDatabaseAsync();
        await using var host = new PostgresConversationApiFactory(db.StoreFor(database));
        using var client = host.ClientFor(host.NewUser(UserRole.Supervisor, "supervisor"));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var tenant = ConversationOwnershipApiFactory.Tenant;
        var agents = new InMemoryAgentStore();
        var liveness = new InMemoryAgentLivenessStore(time);
        var agent = new Agent
        {
            AgentId = EntityId.New(),
            TenantId = tenant,
            UserId = EntityId.New(),
            DisplayName = "Back online",
            State = AgentState.Available,
            CreatedAt = time.GetUtcNow(),
        };
        await agents.SaveAsync(agent, CancellationToken.None);
        await liveness.TouchAsync(tenant, agent.AgentId, TimeSpan.FromHours(1), "node-1", CancellationToken.None);
        using var rescue = new RescueReplayRig(
            db.StoreFor(database), tenant: tenant.Value, queueId: s_queue, time: time, liveness: liveness, agents: agents);
        var original = SeedStuck(host, agent.AgentId, leftByV2450: true).ConversationId;

        var response = await client.PostAsJsonAsync(RetryCallbackRoute(original), new { });
        // The host stamps the re-arm with the wall clock, the rig counts the grace from its own start.
        time.SetUtcNow(DateTimeOffset.UtcNow + Grace);
        await rescue.Worker.SweepOnceAsync(CancellationToken.None);
        await rescue.SettleAsync();

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        rescue.Dials.Should().ContainSingle("a supervisor asked for this call");
        rescue.AuditsOf(Escalated).Should().BeEmpty();
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateNotClear_WhenAnotherReplicaTakesTheDropAfterADisabledTenantsSweepReadIt()
    {
        var database = await db.CreateDatabaseAsync();
        var store = new ProbeConversationStore(db.StoreFor(database), detached: false);
        var other = db.StoreFor(database);
        using var rescue = new RescueReplayRig(store);
        rescue.AuthConfig.SeedVoiceCallbackGraceSeconds(rescue.Tenant.Value, 0);
        var original = await rescue.SeedDroppedOriginalAsync();
        var taken = false;
        var reads = 0;
        store.OnRead(original, (_, _) =>
        {
            if (Interlocked.Increment(ref reads) == 1)
                taken = other.TryApplyRescueStepAsync(
                    rescue.Tenant, original, RescueStepExpectation.PendingWithNoAttemptInFlight() with { NotTaken = true },
                    new RescueStepChange { Set = new Dictionary<string, string> { [CallbackRescueKeys.CallbackRescueTaken] = "true" } },
                    CancellationToken.None).GetAwaiter().GetResult();
        });

        await rescue.Worker.SweepOnceAsync(CancellationToken.None);

        taken.Should().BeTrue("the other replica, whose config still says the rescue is on, took it after the read");
        (await rescue.GetAsync(original))!.Metadata.Should().Contain(
            CallbackRescueKeys.PendingCallbackEval, "true", "a taken original is never cleared");

        await rescue.Worker.SweepOnceAsync(CancellationToken.None);

        (await rescue.GetAsync(original))!.Metadata.Should().Contain(CallbackRescueKeys.CallbackStuck, "true")
            .And.NotContainKey(CallbackRescueKeys.PendingCallbackEval);
        rescue.AuditsOf(Escalated).Should().ContainSingle().Which.Should().Contain("reason", "rescue_disabled");
        rescue.Dials.Should().BeEmpty();
    }
}
