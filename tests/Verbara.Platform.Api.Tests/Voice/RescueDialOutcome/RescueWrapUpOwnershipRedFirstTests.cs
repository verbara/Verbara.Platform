using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.5 (d): design D10, who closes the original while the rescue owns it.
/// A fake clock drives the <see cref="Verbara.Platform.Api.Services.ConversationTimeoutWorker"/> wrap-up pass and the
/// <see cref="Verbara.Platform.Api.Services.CallbackRescueWorker"/> together, every 5 s, over the host's conversation
/// store; the re-arm is the real <c>POST /api/v1/supervisor/conversations/{id}/retry-callback</c>. Today the wrap-up
/// timeout (120 s from the drop) closes both a pending and an escalated original; task 0.4 measured the escalated one
/// ending <c>Closed</c> (state 50) with <c>callbackStuck</c> true.
/// </summary>
[Trait("RedFirst", RedFirstFactAttribute.Change)]
public sealed class RescueWrapUpOwnershipRedFirstTests : IClassFixture<AuthenticatedPlatformApiFactory>
{
    private readonly AuthenticatedPlatformApiFactory _factory;

    public RescueWrapUpOwnershipRedFirstTests(AuthenticatedPlatformApiFactory factory) => _factory = factory;

    private RescueReplayRig Rig(bool dialableTrunk) => new(
        _factory.Services.GetRequiredService<IConversationStore>(),
        AuthenticatedPlatformApiFactory.TestTenantId,
        dialableTrunk,
        withTimeoutWorker: true);

    [RedFirstFact("tasks 1.7 and 2.8 keep a rescue-owned original out of the wrap-up timeout")]
    public async Task WrapUpTimeout_ShouldLeaveThePendingOriginalInWrapUp_WhenTheFirstCallWasBusyAndTheSecondIsDue()
    {
        using var rig = Rig(dialableTrunk: true);
        var original = await rig.SeedDroppedOriginalAsync();

        await rig.RunAsync(TimeSpan.FromSeconds(25));
        await rig.ReplayAsync(RescueCapture.Load("probe-busy.v1.json"));
        await rig.RunAsync(TimeSpan.FromSeconds(105));   // drop + 130 s; the second call was due at drop + 85 s

        var parked = await rig.GetAsync(original);
        parked!.State.Should().Be(ConversationState.WrapUp,
            "a pending rescue owns the original past the 120 s wrap-up timeout (design D10)");
        parked.Metadata.Should().Contain("pendingCallbackEval", "true");
    }

    [RedFirstFact("tasks 1.7 and 2.8 keep a rescue-owned original out of the wrap-up timeout")]
    public async Task WrapUpTimeout_ShouldKeepTheEscalatedOriginalForTheSupervisor_WhenTheRescueEscalated()
    {
        using var rig = Rig(dialableTrunk: false);   // the 0.4 shape: a trunk with no dialable host
        var original = await rig.SeedDroppedOriginalAsync();

        DateTimeOffset? escalatedAt = null;
        await rig.RunAsync(TimeSpan.FromSeconds(60), async () =>
        {
            var current = await rig.GetAsync(original);
            if (escalatedAt is null && current is not null && current.Metadata.ContainsKey("callbackStuck"))
                escalatedAt = rig.Time.GetUtcNow();
        });
        escalatedAt.Should().NotBeNull("an undialable rescue escalates within a minute of the drop");
        await rig.RunAsync(escalatedAt!.Value + TimeSpan.FromSeconds(130) - rig.Time.GetUtcNow());

        var stuck = await rig.Store.ListCallbackStuckAsync(rig.Tenant, CancellationToken.None);
        stuck.Select(c => c.ConversationId).Should().Contain(original,
            "an escalated original stays in the supervisor's stuck view until a supervisor acts (design D10)");
        using var client = _factory.CreateAuthenticatedClient();
        var rearm = await client.PostAsJsonAsync(
            $"/api/v1/supervisor/conversations/{original.Value}/retry-callback", new Dictionary<string, string>());
        rearm.StatusCode.Should().Be(HttpStatusCode.NoContent, "the supervisor's re-arm still accepts it");
    }
}
