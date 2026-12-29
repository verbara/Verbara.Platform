using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Verbara.Platform.Api.Health;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;
using Verbara.Platform.Audit;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.InMemory;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.Dialer.Execution;

namespace Verbara.Platform.Api.Tests.Services;

/// <summary>
/// W5b voice callback rescue, as rescue-callback-follows-the-dial-outcome task 2.3 schedules it (design D2, D5, D8, D10,
/// D11): the real <see cref="CallbackRescueWorker"/> and <see cref="CallbackRescueOutcomeApplier"/> over the InMemory
/// conversation store (every write is a conditional rescue transition), a scripted originator that saves and removes the
/// rescue row as the real one does, a recording dial registry, and a <see cref="FakeTimeProvider"/>. The sweep runs every
/// 5 s of fake time; a dial outcome is handed to the applier the way the observer hands it (tests of the observer itself
/// are <c>RescueDialOutcomeObserverTests</c>).
/// </summary>
public sealed class CallbackRescueWorkerTests
{
    private const string Tenant = "tenant-1";
    private const string OriginQueue = "queue-origin-1";
    private const string Number = "+15551230000";
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(25);

    // ─── Grace, worthiness, take, clear ─────────────────────────────────────────

    [Fact]
    public async Task SweepOnceAsync_ShouldNoOp_WhenNotLeader()
    {
        using var ctx = new TestContext(isLeader: false);
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - TimeSpan.FromMinutes(1));

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        (await ctx.GetAsync(original)).Metadata.Should().Contain("pendingCallbackEval", "true").And.NotContainKey("callbackRescueTaken");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldNotCall_WhenWithinGrace()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - TimeSpan.FromSeconds(10));

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        var stored = await ctx.GetAsync(original);
        stored.Metadata.Should().Contain("pendingCallbackEval", "true", "a later sweep re-evaluates it");
        stored.Metadata.Should().NotContainKey("callbackRescueTaken").And.NotContainKey("callbackStuck");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldPersistTheAttemptBeforeSendingIt_WhenTheGraceHasPassed()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);

        await ctx.SweepAsync();

        var send = ctx.Originator.Sends.Should().ContainSingle().Subject;
        send.Attempt.Should().Be(1);
        send.Plan.DialNumber.Should().Be(Number);
        send.Plan.OriginalId.Should().Be(original);
        // What the store held when the send ran: the attempt counted and its record committed (design D2).
        send.OriginalAtSend.Should().Contain("callbackAttempts", "1");
        send.OriginalAtSend.Should().Contain("callbackDialState", "sending");
        send.OriginalAtSend.Should().Contain("callbackDialRescueId", send.RescueId.Value);
        send.OriginalAtSend.Should().Contain("callbackDialActionId", "rescue-" + send.RescueId.Value);
        send.OriginalAtSend.Should().Contain("callbackDialAttempt", "1");
        send.OriginalAtSend.Should().Contain("callbackRescueTaken", "true");
        send.Deadline.Should().Be(send.StartedAt + TimeSpan.FromSeconds(62), "persist + 2 s action timeout + 30 s ring + 30 s margin");

        var stored = await ctx.GetAsync(original);
        stored.State.Should().Be(ConversationState.WrapUp, "an accepted dial is not yet a reached customer");
        stored.Metadata.Should().Contain("pendingCallbackEval", "true").And.Contain("callbackDialState", "accepted");
        ctx.AuditsOf("conversation.callback.enqueued").Should().BeEmpty();
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldClearWithoutTaking_WhenCleanEndAndAgentAlive()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, agentLegAbnormal: false, agentAlive: true);

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        var stored = await ctx.GetAsync(original);
        stored.Metadata.Should().NotContainKey("pendingCallbackEval", "a clean hangup with the agent present is an ordinary wrap-up");
        stored.Metadata.Should().NotContainKey("callbackRescueTaken", "an unworthy original is never taken (design D10)");
        stored.Metadata.Should().NotContainKey("callbackEnqueued");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldTakeAndCall_WhenCleanEndButAgentNotAlive()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, agentLegAbnormal: false, agentAlive: false);

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().ContainSingle();
        (await ctx.GetAsync(original)).Metadata.Should().Contain("callbackRescueTaken", "true");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldTakeTheOriginalOnce_WhenTwoWorkersSweepIt()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        using var second = ctx.CreateWorker();

        await ctx.SweepAsync();
        await second.SweepOnceAsync(CancellationToken.None);

        ctx.Originator.Sends.Should().ContainSingle("the second worker finds the attempt in flight and never calls again");
        var stored = await ctx.GetAsync(original);
        stored.Metadata.Should().Contain("callbackRescueTaken", "true").And.Contain("callbackAttempts", "1");

        // The take step's own predicate: a take from a read made before the first take changes nothing.
        var lateTake = await ctx.Store.TryApplyRescueStepAsync(ctx.TenantId, original, new RescueStepExpectation
        {
            Ownership = RescueOwnership.Pending,
            NotTaken = true,
            DialActionId = string.Empty,
            DialStates = [string.Empty],
        }, new RescueStepChange
        {
            Set = new Dictionary<string, string>(StringComparer.Ordinal) { ["callbackRescueTaken"] = "true", ["marker"] = "late" },
        }, CancellationToken.None);
        lateTake.Should().BeFalse();
        (await ctx.GetAsync(original)).Metadata.Should().NotContainKey("marker");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldClearPending_WhenGraceDisabled()
    {
        using var ctx = new TestContext();
        ctx.AuthConfig.SeedVoiceCallbackGraceSeconds(Tenant, 0);   // voice rescue disabled for the tenant
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - TimeSpan.FromHours(1));

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        (await ctx.GetAsync(original)).Metadata.Should().NotContainKey("pendingCallbackEval").And.NotContainKey("callbackStuck");
        ctx.AuditsOf("conversation.callback.escalated").Should().BeEmpty("the rescue had not taken this drop");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldClearPending_WhenEvalSinceMalformed()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: c => c.SetMetadata("callbackEvalSince", "not-a-timestamp"));

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        (await ctx.GetAsync(original)).Metadata.Should().NotContainKey("pendingCallbackEval").And.NotContainKey("callbackStuck");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateMaxAttemptsWithoutCalling_WhenTheCountAlreadyReachedTheCap()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: c => c.SetMetadata("callbackAttempts", "3"));

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        await ctx.AssertStuckAsync(original, "max_attempts");
    }

    // ─── Only busy, no answer and congestion are retried, spaced and capped ──────

    [Theory]
    [InlineData("busy")]
    [InlineData("no_answer")]
    [InlineData("congestion")]
    public async Task SweepOnceAsync_ShouldPlaceTheSecondCallOnlyAfterTheFirstDelay_WhenTheFirstCallFailedRetryably(string className)
    {
        var outcome = className switch
        {
            "busy" => RescueDialOutcomeClass.Busy,
            "no_answer" => RescueDialOutcomeClass.NoAnswer,
            _ => RescueDialOutcomeClass.Congestion,
        };
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        var failedAt = ctx.Now;
        await ctx.DeliverAsync(original, outcome, cause: 17);

        var failed = ctx.AuditsOf("conversation.callback.failed").Should().ContainSingle().Subject;
        failed.Should().Contain("attempt", "1").And.Contain("outcome_class", className).And.Contain("cause", "17");
        var stored = await ctx.GetAsync(original);
        stored.State.Should().Be(ConversationState.WrapUp);
        stored.Metadata.Should().Contain("pendingCallbackEval", "true").And.NotContainKey("callbackDialState");
        stored.Metadata.Should().Contain("callbackNextAttemptAt", (failedAt + TimeSpan.FromMinutes(1)).ToString("O", CultureInfo.InvariantCulture));

        await ctx.RunAsync(TimeSpan.FromSeconds(30));
        ctx.Originator.Sends.Should().ContainSingle("no call is placed 30 s after the failure");

        await ctx.RunAsync(TimeSpan.FromSeconds(35));
        ctx.Originator.Sends.Should().HaveCount(2, "the second call is placed once the first delay (1 min) has passed");
        ctx.Originator.Sends[1].Attempt.Should().Be(2);
        ctx.Originator.Sends[1].StartedAt.Should().BeOnOrAfter(failedAt + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateMaxAttemptsWithoutAFourthCall_WhenTheThirdCallFailedWithNoAnswer()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.NoAnswer);
        await ctx.RunAsync(TimeSpan.FromSeconds(60));
        ctx.Originator.Sends.Should().HaveCount(2);
        var secondFailedAt = ctx.Now;
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.NoAnswer);

        await ctx.RunAsync(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(5));
        ctx.Originator.Sends.Should().HaveCount(2, "the third call waits the second delay (5 min) after the second failure");
        await ctx.RunAsync(TimeSpan.FromSeconds(5));
        ctx.Originator.Sends.Should().HaveCount(3);
        ctx.Originator.Sends[2].StartedAt.Should().BeOnOrAfter(secondFailedAt + TimeSpan.FromMinutes(5));
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.NoAnswer);

        await ctx.RunAsync(TimeSpan.FromMinutes(10));

        ctx.Originator.Sends.Should().HaveCount(3, "no fourth call is ever placed");
        await ctx.AssertStuckAsync(original, "max_attempts");
        ctx.AuditsOf("conversation.callback.failed").Should().HaveCount(3);
    }

    // ─── An undialable rescue goes to the supervisor at once ─────────────────────

    [Fact]
    public async Task ApplyOutcomeAsync_ShouldEscalateUndialableWithoutAnotherCall_WhenTheFirstCallIsUndialable()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();

        await ctx.DeliverAsync(original, RescueDialOutcomeClass.Undialable, cause: 1);
        await ctx.RunAsync(TimeSpan.FromMinutes(10));

        ctx.Originator.Sends.Should().ContainSingle("an invalid number is never called again");
        await ctx.AssertStuckAsync(original, "undialable");
        ctx.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "undialable");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateOriginateFailedKeepingTheAttempt_WhenAsteriskRefusesTheDial()
    {
        using var ctx = new TestContext();
        ctx.Originator.SendResults.Enqueue(new RescueDialSendResult(RescueDialSendState.Refused, Error: "rejected"));
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);

        await ctx.SweepAsync();
        await ctx.RunAsync(TimeSpan.FromMinutes(10));

        ctx.Originator.Sends.Should().ContainSingle();
        var stored = await ctx.AssertStuckAsync(original, "originate_failed");
        stored.Metadata.Should().Contain("callbackAttempts", "1", "a refused dial is counted");
        (await ctx.RescueRowsAsync()).Should().BeEmpty("the refused dial's row is removed");
    }

    // ─── A rescue that cannot be dialed is escalated without spending an attempt ─

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateNoTrunkWithoutADial_WhenTheTenantHasNoTrunk()
    {
        using var ctx = new TestContext();
        ctx.Originator.Resolutions.Enqueue(RescueDialResolution.Refused(RescueDialNotDialable.NoTrunk));
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty("no Originate is sent");
        var stored = await ctx.AssertStuckAsync(original, "no_trunk");
        stored.Metadata.Should().NotContainKey("callbackAttempts", "no attempt is counted");
        (await ctx.RescueRowsAsync()).Should().BeEmpty("no rescue conversation is saved");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateNoTrunkKeepingOneAttempt_WhenTheTrunkIsNotDialableOnTheSecondCall()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.Busy, cause: 17);
        ctx.Originator.Resolutions.Enqueue(RescueDialResolution.Refused(RescueDialNotDialable.NoTrunk));

        await ctx.RunAsync(TimeSpan.FromSeconds(65));

        ctx.Originator.Sends.Should().ContainSingle("no Originate is sent for the second call");
        var stored = await ctx.AssertStuckAsync(original, "no_trunk");
        stored.Metadata.Should().Contain("callbackAttempts", "1", "the second call is not spent");
        (await ctx.RescueRowsAsync()).Should().BeEmpty("no rescue conversation is saved for it");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateNoNumberOrQueue_WhenTheOriginalCarriesNoNumber()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: c => c.RemoveMetadata("callbackNumber"));

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        ctx.Originator.Resolves.Should().Be(0, "nothing to resolve without a number");
        (await ctx.AssertStuckAsync(original, "no_number_or_queue")).Metadata.Should().NotContainKey("callbackAttempts");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateNoNumberOrQueue_WhenTheResolveStepFindsNoQueue()
    {
        using var ctx = new TestContext();
        ctx.Originator.Resolutions.Enqueue(RescueDialResolution.Refused(RescueDialNotDialable.NoNumberOrQueue));
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        (await ctx.AssertStuckAsync(original, "no_number_or_queue")).Metadata.Should().NotContainKey("callbackAttempts");
    }

    // ─── A dial that never reached Asterisk does not spend the customer's attempts ─

    [Fact]
    public async Task SweepOnceAsync_ShouldCountNoAttempt_WhenTheVoiceConnectionIsDownForThreeSweeps()
    {
        using var ctx = new TestContext();
        ctx.Voice.State = AmiConnectionState.Reconnecting;
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);

        await ctx.SweepAsync();
        await ctx.RunAsync(TimeSpan.FromSeconds(25));
        await ctx.RunAsync(TimeSpan.FromSeconds(25));

        ctx.Originator.Sends.Should().BeEmpty();
        ctx.Originator.Resolves.Should().Be(0, "the pre-check runs before the resolve step");
        var stored = await ctx.GetAsync(original);
        stored.Metadata.Should().NotContainKey("callbackAttempts", "no attempt is counted");
        stored.Metadata.Should().Contain("pendingCallbackEval", "true").And.NotContainKey("callbackStuck");

        ctx.Voice.State = AmiConnectionState.Connected;
        await ctx.RunAsync(TimeSpan.FromSeconds(5));
        ctx.Originator.Sends.Should().ContainSingle().Which.Attempt.Should().Be(1, "the first call is still call 1");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldGiveTheAttemptBack_WhenTheExecutorReportsAnOpenCircuit()
    {
        using var ctx = new TestContext();
        ctx.Originator.SendResults.Enqueue(new RescueDialSendResult(RescueDialSendState.Unsent, OriginateSkipReason.CircuitBreakerOpen));
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().ContainSingle().Which.OriginalAtSend.Should().Contain("callbackAttempts", "1");
        var stored = await ctx.GetAsync(original);
        stored.Metadata.Should().Contain("callbackAttempts", "0", "the attempt count is back to 0");
        stored.Metadata.Should().NotContainKey("callbackDialState").And.NotContainKey("callbackDialActionId");
        stored.Metadata.Should().Contain("pendingCallbackEval", "true").And.Contain("callbackRescueTaken", "true",
            "a refund keeps the take (design D10)");
        (await ctx.RescueRowsAsync()).Should().BeEmpty("no rescue conversation is left");

        await ctx.RunAsync(TimeSpan.FromSeconds(5));
        ctx.Originator.Sends.Should().HaveCount(2, "a later sweep tries again");
        ctx.Originator.Sends[1].Attempt.Should().Be(1);
    }

    // ─── Each rescue call that never reaches Asterisk is bounded in time ─────────

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateVoiceUnavailable_WhenTheFirstCallFellDueTenMinutesAgoWithNothingSent()
    {
        using var ctx = new TestContext();
        ctx.Voice.State = AmiConnectionState.Disconnected;
        var dueAt = ctx.Now;
        var original = await ctx.SeedDroppedAsync(evalSince: dueAt - Grace);

        await ctx.SweepAsync();
        await ctx.RunAsync(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(5));
        var stillPending = await ctx.GetAsync(original);
        stillPending.Metadata.Should().NotContainKey("callbackStuck", "one sweep before the window ends it is still pending");

        await ctx.RunAsync(TimeSpan.FromSeconds(5));

        ctx.Now.Should().Be(dueAt + TimeSpan.FromMinutes(10));
        ctx.Originator.Sends.Should().BeEmpty();
        await ctx.AssertStuckAsync(original, "voice_unavailable");
    }

    [Theory]
    [InlineData("circuit")]
    [InlineData("trunk")]
    [InlineData("connection")]
    public async Task SweepOnceAsync_ShouldRefundEachSweepAndEscalateAtTheWindow_WhenTheSecondCallNeverReachesAsterisk(string failure)
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.Busy, cause: 17);
        var secondDue = ctx.Now + TimeSpan.FromMinutes(1);
        switch (failure)
        {
            case "circuit":
                ctx.Originator.DefaultSendResult = new RescueDialSendResult(RescueDialSendState.Unsent, OriginateSkipReason.CircuitBreakerOpen);
                break;
            case "trunk":
                ctx.Originator.DefaultSendResult = new RescueDialSendResult(RescueDialSendState.Unsent, OriginateSkipReason.TrunkUnhealthy);
                break;
            default:
                ctx.Voice.State = AmiConnectionState.Disconnected;
                break;
        }

        var sweepsBefore = ctx.Originator.Sends.Count;
        await ctx.RunAsync(secondDue + TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(5) - ctx.Now, async () =>
        {
            var current = await ctx.GetAsync(original);
            current.Metadata.Should().Contain("callbackAttempts", "1", "every try of call 2 is refunded (or never persisted)");
            current.Metadata.Should().NotContainKey("callbackStuck", "the window has not passed yet");
            current.Metadata.Should().NotContainKey("callbackDialState");
        });
        if (failure == "connection")
            ctx.Originator.Sends.Count.Should().Be(sweepsBefore, "the pre-check persists nothing and sends nothing");
        else
            ctx.Originator.Sends.Count.Should().BeGreaterThan(sweepsBefore + 100, "each sweep tries call 2 and is refunded");

        await ctx.RunAsync(TimeSpan.FromSeconds(5));

        ctx.Now.Should().Be(secondDue + TimeSpan.FromMinutes(10));
        var stuck = await ctx.AssertStuckAsync(original, "voice_unavailable");
        stuck.Metadata.Should().Contain("callbackAttempts", "1");
        (await ctx.RescueRowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldGiveAReArmedRescueAFreshWindow_WhenTheConnectionIsDown()
    {
        using var ctx = new TestContext();
        ctx.Voice.State = AmiConnectionState.Disconnected;
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.RunAsync(TimeSpan.FromMinutes(10));
        await ctx.AssertStuckAsync(original, "voice_unavailable");
        await ctx.RunAsync(TimeSpan.FromMinutes(20));   // 30 min after the drop

        var rearmedAt = ctx.Now;
        (await ctx.ReArmAsync(original)).Should().BeTrue();
        await ctx.RunAsync(Grace + TimeSpan.FromSeconds(5));
        (await ctx.GetAsync(original)).Metadata.Should().NotContainKey("callbackStuck",
            "the first sweep after the re-armed grace does not escalate");

        await ctx.RunAsync(rearmedAt + Grace + TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(5) - ctx.Now);
        (await ctx.GetAsync(original)).Metadata.Should().NotContainKey("callbackStuck", "the fresh window has not passed");
        await ctx.RunAsync(TimeSpan.FromSeconds(5));

        ctx.Now.Should().Be(rearmedAt + Grace + TimeSpan.FromMinutes(10));
        var stuck = await ctx.AssertStuckAsync(original, "voice_unavailable", times: 2);
        stuck.Metadata.Should().Contain("callbackRescueTaken", "true", "the re-arm keeps the take");
        ctx.Originator.Sends.Should().BeEmpty();
    }

    // ─── Each tenant sets its rescue retries to 0, 1 or 2 ───────────────────────

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    public async Task SweepOnceAsync_ShouldPlaceOnePlusTheTenantRetries_WhenEveryCallIsNotAnswered(int retries, int calls)
    {
        using var ctx = new TestContext();
        ctx.AuthConfig.SeedVoiceCallbackMaxRetries(Tenant, retries);
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();

        for (var call = 1; call <= calls; call++)
        {
            ctx.Originator.Sends.Should().HaveCount(call);
            await ctx.DeliverAsync(original, RescueDialOutcomeClass.NoAnswer);
            // The next call, if the cap allows one, is due one retry delay after this failure (1 min, then 5 min).
            await ctx.RunAsync(ctx.Rescue.RetryDelays[Math.Min(call, 2) - 1]);
        }

        await ctx.RunAsync(TimeSpan.FromMinutes(6));

        ctx.Originator.Sends.Should().HaveCount(calls, "the tenant's cap allows 1 + its retries");
        await ctx.AssertStuckAsync(original, "max_attempts");
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(3, 3)]
    [InlineData(-1, 1)]
    public void CapFor_ShouldNeverExceedThreeCalls_WhenTheTenantRetriesAreOutOfRange(int retries, int cap) =>
        CallbackRescueOutcomeApplier.CapFor(retries).Should().Be(cap);

    // ─── A missing dial outcome is bounded ──────────────────────────────────────

    [Fact]
    public async Task SweepOnceAsync_ShouldRemoveTheRowAndEscalateNoOutcome_WhenTheOutcomeNeverArrivesAndNoCallExists()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        var send = ctx.Originator.Sends.Single();

        await ctx.RunAsync(send.Deadline - ctx.Now - TimeSpan.FromSeconds(1));
        ctx.AuditsOf("conversation.callback.failed").Should().BeEmpty("nothing is decided before the deadline");
        (await ctx.RescueRowsAsync()).Should().ContainSingle();

        await ctx.RunAsync(TimeSpan.FromSeconds(5) + ctx.Rescue.RowSettle);

        (await ctx.RescueRowsAsync()).Should().BeEmpty("an unlinked Queued row is removed by the sweep that won the deadline");
        ctx.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
        await ctx.AssertStuckAsync(original, "no_outcome");
        ctx.Originator.Sends.Should().ContainSingle();
        ctx.Registry.Forgotten.Should().Contain(send.DialId);
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldResolveAndKeepTheRow_WhenTheOutcomeWasLostButAnAgentTookTheRow()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        var send = ctx.Originator.Sends.Single();
        var row = (await ctx.RescueRowsAsync()).Single();
        row.Owner = ConversationOwner.ForAgent(EntityId.New());
        row.State = ConversationState.Closed;   // an agent took it and the short call already ended
        await ctx.Store.SaveAsync(row, CancellationToken.None);

        await ctx.RunAsync(send.Deadline - ctx.Now + TimeSpan.FromSeconds(5) + ctx.Rescue.RowSettle);

        (await ctx.RescueRowsAsync()).Should().ContainSingle("the served rescue conversation is kept");
        var stored = await ctx.GetAsync(original);
        stored.State.Should().Be(ConversationState.Resolved);
        stored.Metadata.Should().Contain("callbackEnqueued", "true").And.NotContainKey("pendingCallbackEval");
        ctx.AuditsOf("conversation.callback.enqueued").Should().ContainSingle().Which.Should().Contain("attempt", "1");
        ctx.AuditsOf("conversation.callback.failed").Should().BeEmpty();
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldResolve_WhenTheOutcomeWasLostAndTheRowIsLinkedToACallStillUp()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        var send = ctx.Originator.Sends.Single();
        var row = (await ctx.RescueRowsAsync()).Single();
        row.VoiceLinkedId = send.DialId;
        await ctx.Store.SaveAsync(row, CancellationToken.None);
        ctx.CallLiveness.Set(send.DialId, RescueCallState.Answered);

        await ctx.RunAsync(send.Deadline - ctx.Now + TimeSpan.FromSeconds(5));

        (await ctx.GetAsync(original)).State.Should().Be(ConversationState.Resolved);
        ctx.AuditsOf("conversation.callback.enqueued").Should().ContainSingle();
        (await ctx.RescueRowsAsync()).Should().ContainSingle();
    }

    // ─── Each rescue attempt is recorded before its dial is sent ────────────────

    [Fact]
    public async Task SweepOnceAsync_ShouldApplyTheOutcomeAndLoseTheAcceptedStep_WhenTheOutcomeArrivesBeforeTheActionResponse()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        ctx.Originator.OnSend = send => ctx.DeliverAsync(original, RescueDialOutcomeClass.Busy, cause: 17);

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "busy");
        var stored = await ctx.GetAsync(original);
        stored.Metadata.Should().NotContainKey("callbackDialState", "the later accepted step changes nothing");
        stored.Metadata.Should().Contain("callbackAttempts", "1").And.ContainKey("callbackNextAttemptAt");
        ctx.AuditsOf("conversation.callback.enqueued").Should().BeEmpty();
    }

    [Theory]
    [InlineData("sending")]
    [InlineData("accepted")]
    [InlineData("uncertain")]
    public async Task SweepOnceAsync_ShouldNotRedialBeforeTheDeadlineAndEscalateNoOutcomeAtIt_WhenARestartLeftARecordWithNoEntry(string dialState)
    {
        using var ctx = new TestContext();
        var startedAt = ctx.Now;
        var rescueId = EntityId.New();
        var deadline = RescueDialEntry.DeadlineFor(startedAt, ctx.Rescue.OutcomeMargin);
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: c =>
        {
            c.SetMetadata("callbackRescueTaken", "true");
            c.SetMetadata("callbackAttempts", "1");
            c.SetMetadata("callbackDialRescueId", rescueId.Value);
            c.SetMetadata("callbackDialActionId", RescueDialEntry.IdFor(rescueId));
            c.SetMetadata("callbackDialAttempt", "1");
            c.SetMetadata("callbackDialStartedAt", startedAt.ToString("O", CultureInfo.InvariantCulture));
            c.SetMetadata("callbackDialDeadline", deadline.ToString("O", CultureInfo.InvariantCulture));
            c.SetMetadata("callbackDialState", dialState);
        });

        // The replica that recorded call 1 stopped; this one has no routing entry for it.
        await ctx.RunAsync(deadline - ctx.Now - TimeSpan.FromSeconds(1));

        ctx.Originator.Sends.Should().BeEmpty("no second call is placed before the deadline");
        ctx.Registry.Rebuilt.Should().ContainSingle("the sweep rebuilds the routing entry from the durable record")
            .Which.ActionId.Should().Be(RescueDialEntry.IdFor(rescueId));
        (await ctx.GetAsync(original)).Metadata.Should().Contain("callbackAttempts", "1", "call 1 is still counted");

        await ctx.RunAsync(TimeSpan.FromSeconds(5));

        ctx.Originator.Sends.Should().BeEmpty();
        var stuck = await ctx.AssertStuckAsync(original, "no_outcome");
        stuck.Metadata.Should().Contain("callbackAttempts", "1");
        ctx.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldRebuildAnEntryThatAppliesTheLateOutcome_WhenARestartFollowedTheActionResponse()
    {
        // Replica A sends call 1 and records it accepted, then stops; replica B (a new observer, the same store) rebuilds
        // the entry from the record, and the dial's outcome, still to come, is applied through it.
        var store = new InMemoryConversationStore();
        Verbara.Sdk.Ami.Actions.OriginateAction sent;
        DateTimeOffset startedAt;
        EntityId original;
        using (var before = new RescueReplayRig(store))
        {
            original = await before.SeedDroppedOriginalAsync();
            await before.RunAsync(Grace);
            sent = before.Dials.Should().ContainSingle().Subject;
            var record = (await before.GetAsync(original))!.Metadata;
            record.Should().Contain("callbackDialState", "accepted");
            startedAt = DateTimeOffset.Parse(record["callbackDialStartedAt"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        using var after = new RescueReplayRig(store);
        after.Time.SetUtcNow(startedAt);
        after.Observer.IsTracking(sent.ActionId!).Should().BeFalse("the new replica has no routing entry yet");
        await after.RunAsync(TimeSpan.FromSeconds(5));
        after.Observer.IsTracking(sent.ActionId!).Should().BeTrue("the sweep rebuilt it from the durable record");

        await after.Connection.ReplayAsync(RescueCapture.Load("probe-busy.v1.json").For(sent));
        await after.SettleAsync();

        var failed = after.AuditsOf("conversation.callback.failed").Should().ContainSingle().Subject;
        failed.Should().Contain("outcome_class", "busy").And.Contain("cause", "17");
        var stored = await after.GetAsync(original);
        stored!.Metadata.Should().ContainKey("callbackNextAttemptAt").And.NotContainKey("callbackDialState");
        after.Dials.Should().BeEmpty("the new replica placed no call of its own");
    }

    // ─── A dial that may have been placed counts as an attempt ──────────────────

    [Fact]
    public async Task SweepOnceAsync_ShouldCountAndWaitForTheOutcome_WhenTheExecutorReportsAFailedWrite()
    {
        using var ctx = new TestContext();
        ctx.Originator.SendResults.Enqueue(new RescueDialSendResult(RescueDialSendState.Uncertain, OriginateSkipReason.FailedAfterWrite));
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        (await ctx.GetAsync(original)).Metadata.Should().Contain("callbackDialState", "uncertain").And.Contain("callbackAttempts", "1");

        await ctx.RunAsync(TimeSpan.FromSeconds(20));
        ctx.Originator.Sends.Should().ContainSingle("no call is placed before the outcome");
        var failedAt = ctx.Now;
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.Busy, cause: 17);

        ctx.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("attempt", "1");
        await ctx.RunAsync(TimeSpan.FromSeconds(55));
        ctx.Originator.Sends.Should().ContainSingle("the second call follows the first delay after the outcome");
        await ctx.RunAsync(TimeSpan.FromSeconds(10));
        ctx.Originator.Sends.Should().HaveCount(2);
        ctx.Originator.Sends[1].Attempt.Should().Be(2);
        ctx.Originator.Sends[1].StartedAt.Should().BeOnOrAfter(failedAt + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldEscalateNoOutcomeWithoutRedialing_WhenAnUncertainSendGetsNoOutcome()
    {
        using var ctx = new TestContext();
        ctx.Originator.ThrowOnSend = new InvalidOperationException("the rescue row could not be saved");
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        (await ctx.GetAsync(original)).Metadata.Should().Contain("callbackDialState", "uncertain");
        ctx.Originator.ThrowOnSend = null;

        await ctx.RunAsync(TimeSpan.FromSeconds(62) + TimeSpan.FromSeconds(5));

        ctx.Originator.Sends.Should().ContainSingle("no second call was placed");
        ctx.AuditsOf("conversation.callback.failed").Should().ContainSingle().Which.Should().Contain("outcome_class", "no_outcome");
        (await ctx.AssertStuckAsync(original, "no_outcome")).Metadata.Should().Contain("callbackAttempts", "1");
    }

    // ─── Test harness ──────────────────────────────────────────────────────────

    // ─── Cancel-on-return (design D7) ─────────────────────────────────────────────

    [Fact]
    public async Task SweepOnceAsync_ShouldCancelWithoutCalling_WhenTheCustomerCalledBackDuringTheGrace()
    {
        // Spec "The customer called back during the grace".
        using var ctx = new TestContext();
        var dropAt = ctx.Now;
        var original = await ctx.SeedDroppedAsync(evalSince: dropAt);
        await ctx.RunAsync(TimeSpan.FromSeconds(10));
        var returned = await ctx.SeedReturnAsync(original, ChannelType.Voice);

        await ctx.RunAsync(Grace + TimeSpan.FromSeconds(5));

        ctx.Originator.Sends.Should().BeEmpty("no Originate is sent to a customer who is already back");
        await ctx.AssertCancelledAsync(original, returned, attempts: 0);
        (await ctx.RescueRowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldPlaceNoSecondCall_WhenTheCustomerCalledBackAfterABusyFirstCall()
    {
        // Spec "The customer called back between two attempts".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.Busy, cause: 17);
        ctx.Originator.Sends.Should().ContainSingle();
        await ctx.RunAsync(TimeSpan.FromSeconds(20));
        var returned = await ctx.SeedReturnAsync(original, ChannelType.Voice);

        await ctx.RunAsync(TimeSpan.FromMinutes(10));

        ctx.Originator.Sends.Should().ContainSingle("no second call is placed once the customer is back");
        ctx.AuditsOf("conversation.callback.failed").Should().ContainSingle();
        await ctx.AssertCancelledAsync(original, returned, attempts: 1);
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldCancel_WhenTheCustomerIsBackOnAnotherChannel()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        var returned = await ctx.SeedReturnAsync(original, ChannelType.WhatsApp, ConversationState.Active);

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        await ctx.AssertCancelledAsync(original, returned, attempts: 0);
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldCall_WhenTheCustomersOtherConversationsAreResolvedOrClosed()
    {
        // An earlier rescue that reached the customer left its original Resolved, and nothing closes it on its own.
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SeedReturnAsync(original, ChannelType.Voice, ConversationState.Resolved);
        await ctx.SeedReturnAsync(original, ChannelType.WhatsApp, ConversationState.Closed);

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().ContainSingle("a resolved or closed conversation is not the customer being served");
        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty();
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldPlaceTheNextCall_WhenTheOnlyOtherOpenConversationIsARescueRowOfThisChain()
    {
        // A rescue row of this original (metadata rescuedFrom) left open is the rescue itself, never the customer being back.
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.NoAnswer, cause: 19);
        var chainRow = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = ctx.TenantId,
            ContactId = (await ctx.GetAsync(original)).ContactId,
            Channel = ChannelType.Voice,
            State = ConversationState.Queued,
            CreatedAt = ctx.Now,
        };
        chainRow.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
        chainRow.SetMetadata(CallbackRescueRow.RescuedFromKey, original.Value);
        await ctx.Store.SaveAsync(chainRow, CancellationToken.None);

        await ctx.RunAsync(TimeSpan.FromSeconds(65));

        ctx.Originator.Sends.Should().HaveCount(2, "a rescue row of this chain does not cancel the rescue");
        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty();
    }

    [Fact]
    public async Task CancelAsync_ShouldAuditOnce_WhenTwoProcessorsCancelTheSameOriginal()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: c => c.SetMetadata("callbackRescueTaken", "true"));
        var returned = await ctx.SeedReturnAsync(original, ChannelType.Voice);
        var expected = RescueStepExpectation.PendingWithNoAttemptInFlight(0);

        var first = await ctx.Applier.CancelAsync(ctx.TenantId, original, expected, 0, returned, "returned", CancellationToken.None);
        var second = await ctx.Applier.CancelAsync(ctx.TenantId, original, expected, 0, returned, "returned", CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeFalse("the second processor's transition finds the original already resolved");
        await ctx.AssertCancelledAsync(original, returned, attempts: 0);
    }

    [Fact]
    public async Task CancelAsync_ShouldChangeNothing_WhenAHumanClosedTheOriginalFirst()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        var returned = await ctx.SeedReturnAsync(original, ChannelType.Voice);
        (await ctx.Store.TryConditionalCloseWrapUpAsync(ctx.TenantId, original, ctx.Now, CancellationToken.None)).Should().BeTrue();

        var won = await ctx.Applier.CancelAsync(
            ctx.TenantId, original, RescueStepExpectation.PendingWithNoAttemptInFlight(0), 0, returned, "returned", CancellationToken.None);

        won.Should().BeFalse();
        (await ctx.GetAsync(original)).State.Should().Be(ConversationState.Closed);
        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty();
    }

    // ─── rescue-callback-follow-ups task 1.2: what is not a return, whose count it is, and the off switch ─────────

    [Fact]
    public async Task EvaluateAsync_ShouldPlaceTheCall_WhenAnOlderStuckOriginalOfTheContactExists()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SeedOfSameContactAsync(original, ConversationState.WrapUp, ctx.Now - TimeSpan.FromHours(1), static c =>
        {
            c.SetMetadata("callbackStuck", "true");
            c.SetMetadata("callbackRescueTaken", "true");
            c.SetMetadata("agentLegAbnormal", "true");
        });

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty(
            "the older escalated drop waits for a supervisor; nobody serves the customer in it");
        ctx.Originator.Sends.Should().ContainSingle().Which.Plan.OriginalId.Should().Be(original);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldEscalateNoNumberOrQueue_WhenAnotherAnonymousCallerIsInACall()
    {
        // Every withheld-number caller resolves to the tenant's one anonymous contact, and the bridge stamps no number for it.
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: c => c.RemoveMetadata("callbackNumber"));
        await ctx.SeedOfSameContactAsync(original, ConversationState.Active, ctx.Now - TimeSpan.FromSeconds(5));

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty("the other call is another person's");
        ctx.Originator.Sends.Should().BeEmpty();
        await ctx.AssertStuckAsync(original, "no_number_or_queue");
    }

    [Fact]
    public async Task EvaluateAsync_ShouldPlaceOneCall_WhenADroppedRescueCallIsTakenOnATenantWithNoRetries()
    {
        using var ctx = new TestContext();
        ctx.AuthConfig.SeedVoiceCallbackMaxRetries(Tenant, 0);
        // An answered rescue call that then lost its agent: the rescue row, with the attempt its originator stamped.
        var rescueRow = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: c =>
        {
            c.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
            c.SetMetadata(CallbackRescueRow.RescuedFromKey, EntityId.New().Value);
            c.SetMetadata("callbackAttempts", "1");
            c.SetMetadata("rescueDialedNumber", Number);
            c.VoiceLinkedId = RescueDialEntry.IdFor(c.ConversationId);
        });

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.escalated").Should().BeEmpty("the inherited count belongs to the earlier drop");
        ctx.Originator.Sends.Should().ContainSingle().Which.Attempt.Should().Be(1);
        await ctx.DeliverAsync(rescueRow, RescueDialOutcomeClass.Busy, cause: 17);
        await ctx.RunAsync(TimeSpan.FromMinutes(10));
        ctx.Originator.Sends.Should().ContainSingle("a tenant with no retries gets one call per drop");
        await ctx.AssertStuckAsync(rescueRow, "max_attempts");
    }

    [Fact]
    public async Task EvaluateAsync_ShouldEscalateRescueDisabled_WhenATakenOriginalIsFoundOnADisabledTenant()
    {
        using var ctx = new TestContext();
        ctx.AuthConfig.SeedVoiceCallbackGraceSeconds(Tenant, 0);
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - TimeSpan.FromMinutes(1), mutate: c =>
        {
            c.SetMetadata("callbackRescueTaken", "true");
            c.SetMetadata("callbackAttempts", "1");
            c.SetMetadata("callbackNextAttemptAt", (c.UpdatedAt!.Value + TimeSpan.FromMinutes(5)).ToString("O", CultureInfo.InvariantCulture));
        });

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        (await ctx.GetAsync(original)).Metadata.Keys.Should().Contain(
            "callbackStuck", "a customer the rescue already called must not vanish: neither pending nor with the supervisor");
        await ctx.AssertStuckAsync(original, "rescue_disabled");
    }

    // ─── rescue-callback-follow-ups task 2.5: the off switch (design D8) ─────────────────────────────────────────

    [Fact]
    public async Task SweepOnceAsync_ShouldLetTheOutcomeDecideFirst_WhenTheTenantIsSwitchedOffWithAnAttemptInFlight()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        ctx.Originator.Sends.Should().ContainSingle();

        ctx.AuthConfig.SeedVoiceCallbackGraceSeconds(Tenant, 0);
        await ctx.SweepAsync();

        (await ctx.GetAsync(original)).Metadata.Should().Contain("pendingCallbackEval", "true")
            .And.ContainKey("callbackDialState", "the call may still be answered").And.NotContainKey("callbackStuck");
        ctx.AuditsOf("conversation.callback.escalated").Should().BeEmpty();

        await ctx.DeliverAsync(original, RescueDialOutcomeClass.Busy, cause: 17);
        await ctx.RunAsync(TimeSpan.FromMinutes(10));

        ctx.Originator.Sends.Should().ContainSingle("no further call on a disabled tenant");
        await ctx.AssertStuckAsync(original, "rescue_disabled");
        ctx.AuditsOf("conversation.callback.escalated").Should().ContainSingle().Which.Should().Contain("attempts", "1");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldSettleTheAttemptAtItsDeadline_WhenItsOutcomeIsLostOnATenantSwitchedOff()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        ctx.AuthConfig.SeedVoiceCallbackGraceSeconds(Tenant, 0);

        await ctx.RunAsync(TimeSpan.FromMinutes(10));

        ctx.Originator.Sends.Should().ContainSingle();
        await ctx.AssertStuckAsync(original, "no_outcome");
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldResolveTheOriginal_WhenTheCallInFlightIsAnsweredAfterTheTenantIsSwitchedOff()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        ctx.AuthConfig.SeedVoiceCallbackGraceSeconds(Tenant, 0);
        await ctx.SweepAsync();

        await ctx.DeliverAsync(original, RescueDialOutcomeClass.Answered);
        await ctx.RunAsync(TimeSpan.FromSeconds(10));

        (await ctx.GetAsync(original)).State.Should().Be(ConversationState.Resolved);
        ctx.AuditsOf("conversation.callback.enqueued").Should().ContainSingle();
        ctx.AuditsOf("conversation.callback.escalated").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvaluateAsync_ShouldPlaceTheCall_WhenADeferralLongerThanTheRescueWindowEndsWithNoReturn(bool newerDroppedAbnormally)
    {
        // A 15 min grace: the older drop falls due at 15:00 and its RescueWindow would end at 25:00. The customer's newer
        // call ended at 14:50, so it stays undecided until 29:50, and its agent resolves it at 27:00.
        using var ctx = new TestContext();
        ctx.AuthConfig.SeedVoiceCallbackGraceSeconds(Tenant, 900);
        var droppedAt = ctx.Now;
        var original = await ctx.SeedDroppedAsync(evalSince: droppedAt);
        await ctx.RunAsync(TimeSpan.FromSeconds(890));
        var endedAt = ctx.Now;
        var newer = await ctx.SeedOfSameContactAsync(original, ConversationState.WrapUp, droppedAt + TimeSpan.FromSeconds(30), c =>
        {
            c.SetMetadata("pendingCallbackEval", "true");
            c.SetMetadata("agentLegAbnormal", newerDroppedAbnormally ? "true" : "false");
            c.SetMetadata("callbackEvalSince", endedAt.ToString("O", CultureInfo.InvariantCulture));
        });

        await ctx.RunAsync(droppedAt + TimeSpan.FromMinutes(27) - ctx.Now);

        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty("the newer wrap-up is not decided yet");
        ctx.AuditsOf("conversation.callback.escalated").Should().BeEmpty("a deferral does not spend the RescueWindow");
        ctx.Originator.Sends.Should().BeEmpty("the older rescue waits for the newer wrap-up's decision");

        var resolved = await ctx.GetAsync(newer);
        resolved.State = ConversationState.Resolved;
        await ctx.Store.SaveAsync(resolved, CancellationToken.None);
        await ctx.RunAsync(TimeSpan.FromSeconds(10));

        ctx.AuditsOf("conversation.callback.escalated").Should().BeEmpty("the due time restarted at the last deferral");
        ctx.Originator.Sends.Should().ContainSingle().Which.Plan.OriginalId.Should().Be(original);
    }

    // ─── rescue-callback-follow-ups task 2.1: the return, the deferral, the newer drop and the shared contact ─────

    [Fact]
    public async Task EvaluateAsync_ShouldPlaceTheCall_WhenTheOnlyOtherIsTheWrapUpOfTheCallBeforeTheDrop()
    {
        // Spec "The wrap-up of the call before the drop is not a return".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SeedOfSameContactAsync(original, ConversationState.WrapUp, ctx.Now - TimeSpan.FromMinutes(5));

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty();
        ctx.Originator.Sends.Should().ContainSingle().Which.Plan.OriginalId.Should().Be(original);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldPlaceTheCall_WhenTheCustomersChatWasOpenedBeforeTheDrop()
    {
        // Spec "A conversation opened before the drop does not cancel".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SeedOfSameContactAsync(
            original, ConversationState.Active, ctx.Now - TimeSpan.FromHours(1), channel: ChannelType.WhatsApp);

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty();
        ctx.Originator.Sends.Should().ContainSingle().Which.Plan.OriginalId.Should().Be(original);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldCancelAsReturned_WhenTheCustomerCameBackAfterTheDropOfAReArmedOriginal()
    {
        // callbackDroppedAt, not the re-stamped callbackEvalSince, says which conversations started after the drop.
        using var ctx = new TestContext();
        var droppedAt = ctx.Now - TimeSpan.FromMinutes(10);
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, createdAt: droppedAt - TimeSpan.FromMinutes(2), mutate: c =>
        {
            c.SetMetadata("callbackRescueTaken", "true");
            c.SetMetadata("callbackDroppedAt", droppedAt.ToString("O", CultureInfo.InvariantCulture));
        });
        var returned = await ctx.SeedOfSameContactAsync(original, ConversationState.Active, droppedAt + TimeSpan.FromSeconds(30));

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().BeEmpty();
        await ctx.AssertCancelledAsync(original, returned, attempts: 0);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldNotCancel_WhenTheRescueRowOfAnotherDropIsStillQueued()
    {
        // Spec "A queued rescue call of another drop is not a return".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SeedOfSameContactAsync(original, ConversationState.Queued, ctx.Now - TimeSpan.FromSeconds(5), static c =>
        {
            c.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
            c.SetMetadata(CallbackRescueRow.RescuedFromKey, "another-original");
        });

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty("no agent took that call");
        ctx.Originator.Sends.Should().ContainSingle().Which.Plan.OriginalId.Should().Be(original);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldDeferThenCancelAsSuperseded_WhenTheAgentOfANewerWrapUpIsConfirmedGone()
    {
        // Spec "A newer wrap-up whose agent vanished is not a return".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        var newer = await ctx.SeedNewerWrapUpInItsGraceAsync(original);

        await ctx.RunAsync(TimeSpan.FromSeconds(15), () => ctx.AssertDeferredAsync(original));
        await ctx.SetAgentOfflineAsync(newer);
        await ctx.RunAsync(TimeSpan.FromSeconds(15));

        await ctx.AssertCancelledAsync(original, newer, attempts: 0, reason: "superseded");
        ctx.Originator.Sends.Should().ContainSingle("the newer drop has its own rescue").Which.Plan.OriginalId.Should().Be(newer);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldDeferThenCancelAsReturned_WhenANewerWrapUpEndsItsGraceWithItsAgentPresent()
    {
        // Spec "A newer wrap-up that ends normally is a return once decided".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        var newer = await ctx.SeedNewerWrapUpInItsGraceAsync(original);

        await ctx.RunAsync(TimeSpan.FromSeconds(15), () => ctx.AssertDeferredAsync(original));
        await ctx.RunAsync(TimeSpan.FromSeconds(15));

        await ctx.AssertCancelledAsync(original, newer, attempts: 0);
        ctx.Originator.Sends.Should().BeEmpty("the customer was served");
    }

    [Fact]
    public async Task EvaluateAsync_ShouldCancelAsSupersededAtOnce_WhenTheRescueAlreadyTookTheNewerWrapUp()
    {
        // Spec "A newer wrap-up the rescue already took supersedes at once".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        var newer = await ctx.SeedNewerWrapUpInItsGraceAsync(original, static c => c.SetMetadata("callbackRescueTaken", "true"));

        await ctx.SweepAsync();

        await ctx.AssertCancelledAsync(original, newer, attempts: 0, reason: "superseded");
        ctx.Originator.Sends.Should().BeEmpty();
    }

    [Fact]
    public async Task EvaluateAsync_ShouldPlaceOneRescue_WhenTheCustomerDropsAgainBeforeTheSecondCall()
    {
        // Spec "Two drops of one customer place one rescue".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        await ctx.DeliverAsync(original, RescueDialOutcomeClass.Busy, cause: 17);
        await ctx.RunAsync(TimeSpan.FromSeconds(50));
        var newer = await ctx.SeedDroppedAsync(evalSince: ctx.Now, contactOf: original, createdAt: ctx.Now - TimeSpan.FromSeconds(30));

        await ctx.RunAsync(TimeSpan.FromSeconds(10));
        ctx.Originator.Sends.Should().ContainSingle("the older drop's second call is not placed");
        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty("the rescue has not taken the newer drop yet");
        (await ctx.GetAsync(original)).Metadata.Should().Contain("pendingCallbackEval", "true");

        await ctx.RunAsync(TimeSpan.FromSeconds(20));         // the newer drop is taken at 15 s; the next sweep cancels
        await ctx.AssertCancelledAsync(original, newer, attempts: 1, reason: "superseded");
        ctx.Originator.Sends.Should().HaveCount(2);
        ctx.Originator.Sends[1].Plan.OriginalId.Should().Be(newer);
        ctx.Originator.Sends[1].Attempt.Should().Be(1);
    }

    [Fact]
    public async Task SweepOnceAsync_ShouldDeferTheOlderRescue_WhenANewerAbnormalDropIsInItsGrace()
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        var newer = await ctx.SeedDroppedAsync(
            evalSince: ctx.Now - TimeSpan.FromSeconds(5), contactOf: original, createdAt: ctx.Now - TimeSpan.FromSeconds(20));

        await ctx.RunAsync(TimeSpan.FromSeconds(15), () => ctx.AssertDeferredAsync(original));
        await ctx.RunAsync(TimeSpan.FromSeconds(10));

        await ctx.AssertCancelledAsync(original, newer, attempts: 0, reason: "superseded");
        ctx.Originator.Sends.Should().ContainSingle("the customer gets one rescue").Which.Plan.OriginalId.Should().Be(newer);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldPlaceTheCall_WhenANewerDropWasResolvedBeforeTheRescueTookIt()
    {
        // Spec "A newer drop resolved before the rescue took it does not supersede".
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SeedDroppedAsync(
            evalSince: ctx.Now - TimeSpan.FromSeconds(5), contactOf: original, createdAt: ctx.Now - TimeSpan.FromSeconds(20),
            mutate: static c => c.State = ConversationState.Resolved);

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty();
        ctx.Originator.Sends.Should().ContainSingle().Which.Plan.OriginalId.Should().Be(original);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("<unknown>")]
    [InlineData(" ")]
    public async Task EvaluateAsync_ShouldEscalateNoNumberOrQueue_WhenTheStampedNumberNamesNoCaller(string number)
    {
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: c => c.SetMetadata("callbackNumber", number));
        await ctx.SeedOfSameContactAsync(original, ConversationState.Active, ctx.Now - TimeSpan.FromSeconds(5));

        await ctx.SweepAsync();

        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty("the contact is shared by many callers");
        ctx.Originator.Resolves.Should().Be(0);
        await ctx.AssertStuckAsync(original, "no_number_or_queue");
    }

    // The staged cases (audit r5, F1): the older drop's first call failed busy and its retry is 5 min away; meanwhile the
    // customer's newer drop was taken, dialed and answered.

    [Fact]
    public async Task RescueSweep_ShouldCancelTheOlderRescueAsSuperseded_WhenTheNewerOneWasAnsweredBeforeItsRetryWasDue()
    {
        // Spec "The newer rescue was answered before the older one's next call".
        using var ctx = new TestContext(retryDelays: [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5)]);
        var (older, newer, newerRow) = await StageAnsweredNewerDropAsync(ctx);

        await ctx.RunAsync(TimeSpan.FromMinutes(5));

        (await ctx.GetAsync(newerRow)).State.Should().Be(ConversationState.Queued, "no agent took the newer rescue's call yet");
        await AssertOlderCancelledWithNoCallAsync(ctx, older, newer, "superseded");
    }

    [Fact]
    public async Task RescueSweep_ShouldCancelTheOlderRescueAsSuperseded_WhenTheAnsweredCustomerLeftTheQueue()
    {
        using var ctx = new TestContext(retryDelays: [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5)]);
        var (older, newer, newerRow) = await StageAnsweredNewerDropAsync(ctx);
        await ctx.UpdateAsync(newerRow, static row => row.State = ConversationState.Abandoned);

        await ctx.RunAsync(TimeSpan.FromMinutes(5));

        await AssertOlderCancelledWithNoCallAsync(ctx, older, newer, "superseded");
    }

    [Fact]
    public async Task RescueSweep_ShouldCancelTheOlderRescueAsReturned_WhenAnAgentTookTheNewerRescueCall()
    {
        using var ctx = new TestContext(retryDelays: [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5)]);
        var (older, _, newerRow) = await StageAnsweredNewerDropAsync(ctx);
        await ctx.UpdateAsync(newerRow, static row =>
        {
            row.Owner = ConversationOwner.ForAgent(EntityId.New());
            row.State = ConversationState.Active;
        });

        await ctx.RunAsync(TimeSpan.FromMinutes(5));

        await AssertOlderCancelledWithNoCallAsync(ctx, older, newerRow, "returned");
    }

    private static async Task<(EntityId Older, EntityId Newer, EntityId NewerRow)> StageAnsweredNewerDropAsync(TestContext ctx)
    {
        var older = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace);
        await ctx.SweepAsync();
        await ctx.DeliverAsync(older, RescueDialOutcomeClass.Busy, cause: 17);
        await ctx.RunAsync(TimeSpan.FromSeconds(30));

        var newer = await ctx.SeedDroppedAsync(evalSince: ctx.Now, contactOf: older, createdAt: ctx.Now - TimeSpan.FromSeconds(20));
        await ctx.RunAsync(Grace);
        ctx.Originator.Sends.Select(s => s.Plan.OriginalId).Should().Equal(older, newer);
        await ctx.DeliverAsync(newer, RescueDialOutcomeClass.Answered);
        (await ctx.GetAsync(newer)).State.Should().Be(ConversationState.Resolved);
        ctx.AuditsOf("conversation.callback.cancelled").Should().BeEmpty("the older drop's retry is not due yet");
        return (older, newer, ctx.Originator.Sends[1].RescueId);
    }

    private static async Task AssertOlderCancelledWithNoCallAsync(TestContext ctx, EntityId older, EntityId other, string reason)
    {
        ctx.Originator.Sends.Should().HaveCount(2, "one call for each drop so far, and none more for a customer already reached");
        var cancelled = ctx.AuditsOf("conversation.callback.cancelled").Should().ContainSingle().Subject;
        cancelled.Should().Contain("reason", reason).And.Contain("other_conversation", other.Value).And.Contain("attempts", "1");
        var stored = await ctx.GetAsync(older);
        stored.State.Should().Be(ConversationState.Resolved);
        stored.Metadata.Should().Contain("callbackCancelled", "true").And.NotContainKey("pendingCallbackEval");
    }

    // ─── Each drop has its own count and its own instant (rescue-callback-follow-ups design D1, D5, D8) ───────────

    private static void DroppedRescueCall(Conversation row)
    {
        row.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
        row.SetMetadata(CallbackRescueRow.RescuedFromKey, EntityId.New().Value);
        row.SetMetadata("callbackAttempts", "2");
        row.SetMetadata("rescueDialedNumber", Number);
        row.VoiceLinkedId = RescueDialEntry.IdFor(row.ConversationId);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldPlaceCallOneThenWaitTheFirstDelay_WhenADroppedRescueCallIsTakenOnADefaultTenant()
    {
        using var ctx = new TestContext();
        var rescueRow = await ctx.SeedDroppedAsync(evalSince: ctx.Now - Grace, mutate: DroppedRescueCall);

        await ctx.SweepAsync();

        ctx.Originator.Sends.Should().ContainSingle().Which.Attempt.Should().Be(1, "the stamped attempt 2 belongs to the earlier drop");
        var failedAt = ctx.Now;
        await ctx.DeliverAsync(rescueRow, RescueDialOutcomeClass.Busy, cause: 17);
        (await ctx.GetAsync(rescueRow)).Metadata.Should().Contain(
            "callbackNextAttemptAt", (failedAt + TimeSpan.FromMinutes(1)).ToString("O", CultureInfo.InvariantCulture));
        await ctx.RunAsync(TimeSpan.FromMinutes(1));
        ctx.Originator.Sends.Select(s => s.Attempt).Should().Equal(1, 2);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "0")]
    public async Task EvaluateAsync_ShouldRecordTheDropInstantAndNoDueTime_WhenTheDropIsTaken(bool rescueRow, string? count)
    {
        // The voice connection is down, so the take is the only write of the sweep.
        using var ctx = new TestContext();
        ctx.Voice.State = AmiConnectionState.Disconnected;
        var droppedAt = ctx.Now - Grace;
        var original = await ctx.SeedDroppedAsync(evalSince: droppedAt, mutate: c =>
        {
            if (rescueRow)
                DroppedRescueCall(c);
            c.SetMetadata("callbackNextAttemptAt", (droppedAt + TimeSpan.FromHours(1)).ToString("O", CultureInfo.InvariantCulture));
        });

        await ctx.SweepAsync();

        var stored = (await ctx.GetAsync(original)).Metadata;
        stored.Should().Contain("callbackRescueTaken", "true")
            .And.Contain("callbackDroppedAt", droppedAt.ToString("O", CultureInfo.InvariantCulture))
            .And.NotContainKey("callbackNextAttemptAt");
        stored.GetValueOrDefault("callbackAttempts").Should().Be(count, "only a rescue row carries another drop's count");
    }

    [Fact]
    public async Task ReArm_ShouldKeepTheDropInstant_WhenALegacyStuckOriginalIsReArmedAfterACustomerReturn()
    {
        // As the image of #834 leaves an escalated original: taken, no callbackDroppedAt, callbackEvalSince = the drop.
        using var ctx = new TestContext();
        var droppedAt = ctx.Now;
        var original = await ctx.SeedDroppedAsync(evalSince: droppedAt, mutate: EscalatedWithNoDropInstant);
        var returned = await ctx.SeedOfSameContactAsync(original, ConversationState.WrapUp, droppedAt + TimeSpan.FromSeconds(30));
        await ctx.RunAsync(TimeSpan.FromMinutes(10));

        (await ctx.ReArmAsync(original)).Should().BeTrue();
        await ctx.RunAsync(Grace);

        ctx.Originator.Sends.Should().BeEmpty("the customer came back 30 s after the drop");
        await ctx.AssertCancelledAsync(original, returned, attempts: 0);
    }

    [Fact]
    public async Task ReArm_ShouldLeaveTheDropInstantAsStored_WhenTheOriginalAlreadyCarriesOne()
    {
        using var ctx = new TestContext();
        using var logs = new LogRecordCapture();
        var droppedAt = (ctx.Now - TimeSpan.FromHours(1)).ToString("O", CultureInfo.InvariantCulture);
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now - TimeSpan.FromMinutes(10), mutate: c =>
        {
            EscalatedWithNoDropInstant(c);
            c.SetMetadata("callbackDroppedAt", droppedAt);
        });

        (await ctx.ReArmAsync(original, logs.CreateLogger("re-arm"))).Should().BeTrue();

        (await ctx.GetAsync(original)).Metadata.Should().Contain("callbackDroppedAt", droppedAt)
            .And.Contain("callbackEvalSince", ctx.Now.ToString("O", CultureInfo.InvariantCulture));
        logs.Records.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-timestamp")]
    public async Task ReArm_ShouldCountTheReArmAsTheDropAndLogOnce_WhenNoEvaluationStartIsReadable(string? evalSince)
    {
        using var ctx = new TestContext();
        using var logs = new LogRecordCapture();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now, mutate: c =>
        {
            EscalatedWithNoDropInstant(c);
            c.RemoveMetadata("callbackEvalSince");
            if (evalSince is not null)
                c.SetMetadata("callbackEvalSince", evalSince);
        });

        (await ctx.ReArmAsync(original, logs.CreateLogger("re-arm"))).Should().BeTrue();
        (await ctx.ReArmAsync(original, logs.CreateLogger("re-arm"))).Should().BeFalse("it is no longer stuck");

        (await ctx.GetAsync(original)).Metadata.Should().Contain("callbackDroppedAt", ctx.Now.ToString("O", CultureInfo.InvariantCulture));
        logs.Records.Should().ContainSingle().Which.Message.Should().Contain(original.Value);
    }

    [Fact]
    public async Task ReArm_ShouldTakeOwnership_WhenTheOriginalWasEscalatedWithoutATakenMark()
    {
        // An image older than #834 escalated it. Its agent ended the call normally and is present, so an untaken drop would be
        // cleared as an ordinary wrap-up; a supervisor asked for this call.
        using var ctx = new TestContext();
        var original = await ctx.SeedDroppedAsync(evalSince: ctx.Now, agentLegAbnormal: false, agentAlive: true, mutate: c =>
        {
            EscalatedWithNoDropInstant(c);
            c.RemoveMetadata("callbackRescueTaken");
        });

        (await ctx.ReArmAsync(original)).Should().BeTrue();
        (await ctx.GetAsync(original)).Metadata.Should().Contain("callbackRescueTaken", "true");
        await ctx.RunAsync(Grace);

        ctx.Originator.Sends.Should().ContainSingle().Which.Attempt.Should().Be(1);
    }

    private static void EscalatedWithNoDropInstant(Conversation original)
    {
        original.RemoveMetadata("pendingCallbackEval");
        original.SetMetadata("callbackStuck", "true");
        original.SetMetadata("callbackRescueTaken", "true");
        original.SetMetadata("callbackAttempts", "3");
    }

    private sealed class TestContext : IDisposable
    {
        private readonly IClusterLeader _leader;
        private readonly InMemoryAgentLivenessStore _liveness;
        private readonly InMemoryAgentStore _agents = new();
        private readonly List<CallbackRescueWorker> _workers = [];

        public TestContext(bool isLeader = true, IReadOnlyList<TimeSpan>? retryDelays = null)
        {
            if (retryDelays is not null)
                Rescue.RetryDelays = retryDelays;
            _leader = Substitute.For<IClusterLeader>();
            _leader.IsLeader.Returns(isLeader);
            _liveness = new InMemoryAgentLivenessStore(Time);
            Originator = new ScriptedOriginator(Store, Time);
            Applier = new CallbackRescueOutcomeApplier(
                Store, AuthConfig, Audit, EventBus, CallLiveness, Options.Create(Rescue), Time,
                NullLogger<CallbackRescueOutcomeApplier>.Instance);
            Worker = CreateWorker();
        }

        public FakeTimeProvider Time { get; } = new(DateTimeOffset.Parse("2026-06-06T10:00:00Z", CultureInfo.InvariantCulture));

        public DateTimeOffset Now => Time.GetUtcNow();

        public TenantId TenantId { get; } = new(Tenant);

        public InMemoryConversationStore Store { get; } = new();

        public InMemoryTenantAuthConfigStore AuthConfig { get; } = new();

        public IAuditService Audit { get; } = Substitute.For<IAuditService>();

        public PlatformEventBus EventBus { get; } = new();

        public VoiceRescueOptions Rescue { get; } = new();

        public FakeRescueCallLiveness CallLiveness { get; } = new();

        public FakeVoiceConnectionStatus Voice { get; } = new();

        public RecordingRescueDialRegistry Registry { get; } = new();

        public ScriptedOriginator Originator { get; }

        public CallbackRescueOutcomeApplier Applier { get; }

        public CallbackRescueWorker Worker { get; }

        public CallbackRescueWorker CreateWorker()
        {
            var worker = new CallbackRescueWorker(
                Store, Originator, Registry, Applier, AuthConfig, _liveness, _agents, Voice, Options.Create(Rescue), _leader,
                NullLogger<CallbackRescueWorker>.Instance, Time);
            _workers.Add(worker);
            return worker;
        }

        /// <summary>
        /// The original as the bridge parks it after a drop, persisted: a new contact's, or that of
        /// <paramref name="contactOf"/>, created 2 min ago unless <paramref name="createdAt"/> says otherwise.
        /// </summary>
        public async Task<EntityId> SeedDroppedAsync(
            DateTimeOffset evalSince, bool agentLegAbnormal = true, bool? agentAlive = null, Action<Conversation>? mutate = null,
            EntityId? contactOf = null, DateTimeOffset? createdAt = null)
        {
            var agentId = EntityId.New();
            var conv = new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = TenantId,
                ContactId = contactOf is { } same ? (await GetAsync(same)).ContactId : EntityId.New(),
                Channel = ChannelType.Voice,
                Owner = ConversationOwner.ForAgent(agentId),
                State = ConversationState.WrapUp,
                CreatedAt = createdAt ?? Now - TimeSpan.FromMinutes(2),
                UpdatedAt = evalSince,
            };
            conv.SetMetadata("pendingCallbackEval", "true");
            conv.SetMetadata("agentLegAbnormal", agentLegAbnormal ? "true" : "false");
            conv.SetMetadata("callbackEvalSince", evalSince.ToString("O", CultureInfo.InvariantCulture));
            conv.SetMetadata("callbackNumber", Number);
            conv.SetMetadata("originQueueId", OriginQueue);
            mutate?.Invoke(conv);
            await Store.SaveAsync(conv, CancellationToken.None);

            if (agentAlive is { } alive)
            {
                await _agents.SaveAsync(new Agent
                {
                    AgentId = agentId,
                    TenantId = TenantId,
                    UserId = EntityId.New(),
                    DisplayName = "Owner",
                    State = AgentState.Available,
                    CreatedAt = Now,
                }, CancellationToken.None);
                if (alive)
                    await _liveness.TouchAsync(TenantId, agentId, TimeSpan.FromHours(1), "node-1", CancellationToken.None);
            }

            return conv.ConversationId;
        }

        public async Task<Conversation> GetAsync(EntityId id) =>
            (await Store.GetByIdAsync(TenantId, id, CancellationToken.None))!;

        /// <summary>
        /// The customer's next call, started after the drop of <paramref name="original"/> (whose own grace ends now) and
        /// ended normally 5 s ago with its agent still present, so its own grace ends in 20 s.
        /// </summary>
        public Task<EntityId> SeedNewerWrapUpInItsGraceAsync(EntityId original, Action<Conversation>? mutate = null) =>
            SeedDroppedAsync(
                evalSince: Now - TimeSpan.FromSeconds(5), agentLegAbnormal: false, agentAlive: true, mutate, contactOf: original,
                createdAt: Now - TimeSpan.FromSeconds(20));

        /// <summary>The agent that owns <paramref name="conversation"/> goes offline.</summary>
        public async Task SetAgentOfflineAsync(EntityId conversation)
        {
            var agent = await _agents.GetByIdAsync(TenantId, (await GetAsync(conversation)).Owner!.OwnerId!.Value, CancellationToken.None);
            agent!.State = AgentState.Offline;
            await _agents.SaveAsync(agent, CancellationToken.None);
        }

        public async Task UpdateAsync(EntityId id, Action<Conversation> change)
        {
            var conversation = await GetAsync(id);
            change(conversation);
            await Store.SaveAsync(conversation, CancellationToken.None);
        }

        /// <summary>
        /// Asserts the sweep that just ran deferred the rescue: still pending, due again now, no call, nothing cancelled.
        /// </summary>
        public async Task AssertDeferredAsync(EntityId original)
        {
            Originator.Sends.Should().BeEmpty("the newer wrap-up is not decided yet");
            AuditsOf("conversation.callback.cancelled").Should().BeEmpty("the newer wrap-up is not decided yet");
            (await GetAsync(original)).Metadata.Should().Contain("pendingCallbackEval", "true")
                .And.Contain("callbackNextAttemptAt", Now.ToString("O", CultureInfo.InvariantCulture));
        }

        /// <summary>A new conversation of the original's contact (the customer back on <paramref name="channel"/>), persisted.</summary>
        public async Task<EntityId> SeedReturnAsync(
            EntityId original, ChannelType channel, ConversationState state = ConversationState.Queued)
        {
            var contact = (await GetAsync(original)).ContactId;
            var conv = new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = TenantId,
                ContactId = contact,
                Channel = channel,
                State = state,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            await Store.SaveAsync(conv, CancellationToken.None);
            return conv.ConversationId;
        }

        /// <summary>Another conversation of the original's contact (voice by default), created at <paramref name="createdAt"/>, persisted.</summary>
        public async Task<EntityId> SeedOfSameContactAsync(
            EntityId original, ConversationState state, DateTimeOffset createdAt, Action<Conversation>? mutate = null,
            ChannelType channel = ChannelType.Voice)
        {
            var conv = new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = TenantId,
                ContactId = (await GetAsync(original)).ContactId,
                Channel = channel,
                State = state,
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
            };
            mutate?.Invoke(conv);
            await Store.SaveAsync(conv, CancellationToken.None);
            return conv.ConversationId;
        }

        /// <summary>
        /// Asserts the rescue was cancelled once (design D7): the original resolved, <c>callbackCancelled</c>, the marker, the
        /// due time and the in-flight record cleared, one <c>conversation.callback.cancelled</c> naming
        /// <paramref name="other"/> with <paramref name="reason"/>, and no escalation or enqueue.
        /// </summary>
        public async Task AssertCancelledAsync(EntityId original, EntityId other, int attempts, string reason = "returned")
        {
            var stored = await GetAsync(original);
            stored.State.Should().Be(ConversationState.Resolved, "another conversation of the customer took over");
            stored.Metadata.Should().Contain("callbackCancelled", "true");
            stored.Metadata.Should().NotContainKey("pendingCallbackEval").And.NotContainKey("callbackNextAttemptAt")
                .And.NotContainKey("callbackDialState").And.NotContainKey("callbackStuck");
            var cancelled = AuditsOf("conversation.callback.cancelled").Should().ContainSingle().Subject;
            cancelled.Should().Contain("other_conversation", other.Value)
                .And.Contain("reason", reason)
                .And.Contain("attempts", attempts.ToString(CultureInfo.InvariantCulture));
            AuditsOf("conversation.callback.escalated").Should().BeEmpty();
            AuditsOf("conversation.callback.enqueued").Should().BeEmpty();
        }

        public async Task SweepAsync()
        {
            await Worker.SweepOnceAsync(CancellationToken.None);
            await Applier.WhenIdleAsync();
        }

        /// <summary>Moves fake time in 1 s steps, sweeping at every 5 s boundary (as the hosted loop does).</summary>
        public async Task RunAsync(TimeSpan duration, Func<Task>? afterEachSweep = null)
        {
            for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += TimeSpan.FromSeconds(1))
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                await Applier.WhenIdleAsync();
                if (Now.ToUnixTimeSeconds() % (long)CallbackRescueWorker.DefaultSweepInterval.TotalSeconds == 0)
                {
                    await SweepAsync();
                    if (afterEachSweep is not null)
                        await afterEachSweep();
                }
            }
        }

        /// <summary>Hands the outcome of the attempt in flight to the applier, as the observer does.</summary>
        public async Task DeliverAsync(EntityId original, RescueDialOutcomeClass outcome, int? cause = null, int? reason = 0)
        {
            var stored = await GetAsync(original);
            var entry = RescueDialEntry.FromRecord(TenantId, original, stored.Metadata);
            entry.Should().NotBeNull("an outcome is delivered for an attempt in flight");
            await Applier.ApplyOutcomeAsync(
                new RescueDialOutcome(entry!, outcome, outcome == RescueDialOutcomeClass.Answered ? 4 : reason, cause, Now),
                CancellationToken.None);
            await Applier.WhenIdleAsync();
        }

        /// <summary>The supervisor's re-arm (the production <see cref="CallbackRescueReArm"/>) of what the store holds now.</summary>
        public async Task<bool> ReArmAsync(EntityId original, ILogger? logger = null) =>
            await CallbackRescueReArm.TryReArmAsync(
                Store, await GetAsync(original), Now, logger ?? NullLogger.Instance, CancellationToken.None);

        public async Task<IReadOnlyList<Conversation>> RescueRowsAsync()
        {
            var page = await Store.ListAsync(TenantId, new ConversationQuery { Page = 1, PageSize = 500 }, CancellationToken.None);
            return [.. page.Items.Where(c => c.Metadata.TryGetValue("direction", out var d) && d == "callback-rescue")];
        }

        public IReadOnlyList<IReadOnlyDictionary<string, string>> AuditsOf(string action) =>
            [.. Audit.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IAuditService.RecordAsync))
                .Select(c => c.GetArguments())
                .Where(a => a[2] is string recorded && recorded == action)
                .Select(a => a[10] as IReadOnlyDictionary<string, string> ?? new Dictionary<string, string>(StringComparer.Ordinal))];

        /// <summary>Asserts the original is escalated (still WrapUp, stuck, marker cleared) and audited with the reason.</summary>
        public async Task<Conversation> AssertStuckAsync(EntityId original, string reason, int times = 1)
        {
            var stored = await GetAsync(original);
            stored.State.Should().Be(ConversationState.WrapUp, "an escalated original waits for the supervisor");
            stored.Metadata.Should().Contain("callbackStuck", "true");
            stored.Metadata.Should().NotContainKey("pendingCallbackEval").And.NotContainKey("callbackDialState")
                .And.NotContainKey("callbackNextAttemptAt");
            var escalations = AuditsOf("conversation.callback.escalated");
            escalations.Should().HaveCount(times);
            escalations[^1].Should().Contain("reason", reason);
            return stored;
        }

        public void Dispose()
        {
            foreach (var worker in _workers)
                worker.Dispose();
            Applier.Dispose();
            EventBus.Dispose();
        }
    }

    /// <summary>A settable <see cref="IVoiceConnectionStatus"/>: connected unless a test says otherwise.</summary>
    private sealed class FakeVoiceConnectionStatus : IVoiceConnectionStatus
    {
        public AmiConnectionState? State { get; set; } = AmiConnectionState.Connected;

        public VoiceConnectionSnapshot Read() => new(IsConfigured: true, State);
    }

    /// <summary>
    /// A scripted <see cref="ICallbackOriginator"/> (internal, so NSubstitute cannot proxy it). The resolve step returns
    /// the queued resolutions, then a plan; the send step records what the store held for the original when it ran, saves
    /// the rescue row (Queued, marked) as the real send step does, and returns the queued results, then
    /// <see cref="DefaultSendResult"/>; an unsent or refused result removes the row again, as the real one does.
    /// </summary>
    private sealed class ScriptedOriginator(InMemoryConversationStore store, TimeProvider time) : ICallbackOriginator
    {
        public Queue<RescueDialResolution> Resolutions { get; } = new();

        public Queue<RescueDialSendResult> SendResults { get; } = new();

        public RescueDialSendResult DefaultSendResult { get; set; } = new(RescueDialSendState.Accepted);

        public Exception? ThrowOnSend { get; set; }

        public Func<SendCall, Task>? OnSend { get; set; }

        public int Resolves { get; private set; }

        public List<SendCall> Sends { get; } = [];

        public Task<RescueDialResolution> ResolveRescueDialAsync(
            TenantId tenantId, EntityId rescuedFrom, string number, EntityId originQueueId, CancellationToken ct)
        {
            Resolves++;
            if (Resolutions.TryDequeue(out var scripted))
                return Task.FromResult(scripted);
            return Task.FromResult(RescueDialResolution.Dialable(new RescueDialPlan
            {
                Tenant = tenantId,
                OriginalId = rescuedFrom,
                DialNumber = number,
                AsteriskQueue = $"{tenantId.Value}-{originQueueId.Value}",
                Target = new Verbara.Platform.Api.Services.OutboundTrunk.DialableTrunkTarget(1, "t-1", "198.51.100.7"),
                CallerId = "",
                CsatMark = false,
            }));
        }

        public async Task<RescueDialSendResult> SendRescueDialAsync(
            RescueDialPlan plan, EntityId rescueId, int attempt, DateTimeOffset startedAt, DateTimeOffset deadline, CancellationToken ct)
        {
            var original = await store.GetByIdAsync(plan.Tenant, plan.OriginalId, ct);
            var call = new SendCall(plan, rescueId, attempt, startedAt, deadline,
                new Dictionary<string, string>(original!.Metadata, StringComparer.Ordinal));
            Sends.Add(call);
            if (ThrowOnSend is { } ex)
                throw ex;

            var row = new Conversation
            {
                ConversationId = rescueId,
                TenantId = plan.Tenant,
                ContactId = original.ContactId,
                Channel = ChannelType.Voice,
                State = ConversationState.Queued,
                CreatedAt = time.GetUtcNow(),
                QueuePriority = -1,
            };
            row.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
            row.SetMetadata("rescuedFrom", plan.OriginalId.Value);
            await store.SaveAsync(row, ct);

            if (OnSend is not null)
                await OnSend(call);

            var result = SendResults.TryDequeue(out var scripted) ? scripted : DefaultSendResult;
            if (result.State is RescueDialSendState.Unsent or RescueDialSendState.Refused)
                await store.TryRemoveRescueRowAsync(plan.Tenant, rescueId, [ConversationState.Queued], requireUnlinked: false, ct);
            return result;
        }

        public sealed record SendCall(
            RescueDialPlan Plan, EntityId RescueId, int Attempt, DateTimeOffset StartedAt, DateTimeOffset Deadline,
            IReadOnlyDictionary<string, string> OriginalAtSend)
        {
            public string DialId => RescueDialEntry.IdFor(RescueId);
        }
    }
}
