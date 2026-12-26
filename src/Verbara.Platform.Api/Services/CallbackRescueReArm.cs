using System.Globalization;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// The supervisor's re-arm of a stuck voice rescue (rescue-callback-follows-the-dial-outcome task 2.6, design D11,
/// Platform/ADR-0054): one <see cref="IConversationStore.TryApplyRescueStepAsync"/> transition from stuck to pending,
/// keyed by what the supervisor's request read. The re-armed rescue starts afresh: <c>callbackStuck</c> goes,
/// <c>pendingCallbackEval</c> and <c>callbackEvalSince</c> are re-stamped (the call falls due at the re-arm + the grace,
/// and its rescue window starts then), <c>callbackAttempts</c> is reset to a fresh cap, and the in-flight record and
/// <c>callbackNextAttemptAt</c> are cleared. <c>callbackRescueTaken</c> is kept (design D10: a re-armed original is
/// still rescue-owned). A re-arm whose original is no longer stuck when it writes (a concurrent re-arm or a human close
/// won) changes nothing.
/// </summary>
internal static class CallbackRescueReArm
{
    /// <summary>
    /// Re-arms <paramref name="loaded"/>, the original as the caller read it, at <paramref name="now"/>; returns whether
    /// this caller won the transition.
    /// </summary>
    public static Task<bool> TryReArmAsync(
        IConversationStore store, Conversation loaded, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(loaded);
        return store.TryApplyRescueStepAsync(loaded.TenantId, loaded.ConversationId, ExpectationOf(loaded), ChangeAt(now), ct);
    }

    /// <summary>
    /// The stuck original as the caller read it: stuck, and the same in-flight record (none, after every escalation), so
    /// a write that changed the rescue since the read refuses the re-arm.
    /// </summary>
    internal static RescueStepExpectation ExpectationOf(Conversation loaded) => new()
    {
        Ownership = RescueOwnership.Stuck,
        DialActionId = Read(loaded, CallbackRescueKeys.DialActionId),
        DialStates = [Read(loaded, CallbackRescueKeys.DialState)],
    };

    /// <summary>The re-arm's patch of the rescue keys at <paramref name="now"/>.</summary>
    internal static RescueStepChange ChangeAt(DateTimeOffset now) => new()
    {
        Set = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CallbackRescueKeys.PendingCallbackEval] = "true",
            [CallbackRescueKeys.EvalSince] = now.ToString("O", CultureInfo.InvariantCulture),
            [CallbackRescueKeys.CallbackAttempts] = "0",
        },
        Remove = [CallbackRescueKeys.CallbackStuck, CallbackRescueKeys.NextAttemptAt, .. CallbackRescueKeys.DialRecord],
    };

    private static string Read(Conversation conv, string key) =>
        conv.Metadata.TryGetValue(key, out var value) ? value : string.Empty;
}
