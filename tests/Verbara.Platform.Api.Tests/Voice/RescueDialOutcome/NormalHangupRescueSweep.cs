using Microsoft.Extensions.Time.Testing;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>One sweep of the production rescue worker, as a test drives it.</summary>
internal interface IRescueSweep : IDisposable
{
    Task SweepOnceAsync();
}

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.8: the wiring of the <c>CallbackRescueWorker</c> the normal-hangup
/// regression (<see cref="NormalHangupPauseRegressionTests"/>) sweeps. It is the one file of the regression that differs
/// between <c>origin/main</c> (the worker's old constructor) and this branch, so the regression's assertions run
/// unmodified on both; the worker reads the agent stores the host's agent lives in.
/// </summary>
internal static class NormalHangupRescueSweep
{
    public static IRescueSweep Create(
        IConversationStore store, TenantId tenant, IAgentLivenessStore liveness, IAgentStore agents, FakeTimeProvider time) =>
        new RigSweep(new RescueReplayRig(store, tenant.Value, time: time, liveness: liveness, agents: agents));

    private sealed class RigSweep(RescueReplayRig rig) : IRescueSweep
    {
        public async Task SweepOnceAsync()
        {
            await rig.Worker.SweepOnceAsync(CancellationToken.None);
            await rig.SettleAsync();
        }

        public void Dispose() => rig.Dispose();
    }
}
