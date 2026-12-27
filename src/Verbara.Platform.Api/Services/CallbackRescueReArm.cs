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
/// <c>callbackNextAttemptAt</c> are cleared. <c>callbackRescueTaken</c> is set (design D10; rescue-callback-follow-ups design
/// D8): a re-armed original is rescue-owned, also one an image without that mark escalated. The drop instant
/// <c>callbackDroppedAt</c> is kept, or, on an original without it, taken from the <c>callbackEvalSince</c> this re-arm
/// replaces (rescue-callback-follow-ups design D1). A re-arm whose original is no longer stuck when it writes (a concurrent re-arm or a human close
/// won) changes nothing.
/// </summary>
internal static partial class CallbackRescueReArm
{
    /// <summary>
    /// Re-arms <paramref name="loaded"/>, the original as the caller read it, at <paramref name="now"/>; returns whether
    /// this caller won the transition.
    /// </summary>
    public static async Task<bool> TryReArmAsync(
        IConversationStore store, Conversation loaded, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(logger);
        // Read before the write: a store may hand out the row itself.
        var dropInstantUnknown = LacksDropInstant(loaded) && !HasEvalInstant(loaded);
        var won = await store.TryApplyRescueStepAsync(
            loaded.TenantId, loaded.ConversationId, ExpectationOf(loaded), ChangeAt(loaded, now), ct).ConfigureAwait(false);
        if (won && dropInstantUnknown)
            LogDropInstantUnknown(logger, loaded.ConversationId.Value, loaded.TenantId.Value);
        return won;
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

    /// <summary>
    /// The re-arm's patch of the rescue keys of <paramref name="loaded"/> at <paramref name="now"/>. An original with no drop
    /// instant gets the evaluation start it was loaded with, the earliest instant it still carries; with none to read, the
    /// re-arm itself, which places the call rather than cancel it on a conversation that may predate the drop.
    /// </summary>
    internal static RescueStepChange ChangeAt(Conversation loaded, DateTimeOffset now)
    {
        var reArmedAt = now.ToString("O", CultureInfo.InvariantCulture);
        var set = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CallbackRescueKeys.PendingCallbackEval] = "true",
            [CallbackRescueKeys.CallbackRescueTaken] = "true",
            [CallbackRescueKeys.EvalSince] = reArmedAt,
            [CallbackRescueKeys.CallbackAttempts] = "0",
        };
        if (LacksDropInstant(loaded))
            set[CallbackRescueKeys.DroppedAt] = HasEvalInstant(loaded) ? Read(loaded, CallbackRescueKeys.EvalSince) : reArmedAt;
        return new RescueStepChange
        {
            Set = set,
            Remove = [CallbackRescueKeys.CallbackStuck, CallbackRescueKeys.NextAttemptAt, .. CallbackRescueKeys.DialRecord],
        };
    }

    private static bool LacksDropInstant(Conversation loaded) =>
        string.IsNullOrWhiteSpace(Read(loaded, CallbackRescueKeys.DroppedAt));

    private static bool HasEvalInstant(Conversation loaded) =>
        CallbackRescueWorker.TryReadInstant(loaded, CallbackRescueKeys.EvalSince, out _);

    private static string Read(Conversation conv, string key) =>
        conv.Metadata.TryGetValue(key, out var value) ? value : string.Empty;

    [LoggerMessage(EventId = 9201, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Conversation {ConversationId} (tenant {TenantId}) carries no readable drop instant; its re-arm counts as the drop.")]
    private static partial void LogDropInstantUnknown(ILogger logger, string conversationId, string tenantId);
}
