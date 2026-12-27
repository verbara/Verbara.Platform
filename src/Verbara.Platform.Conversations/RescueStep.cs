using Verbara.Platform.Core;

namespace Verbara.Platform.Conversations;

/// <summary>
/// The metadata keys the voice callback rescue keeps on the original conversation (rescue-callback-follows-the-dial-outcome,
/// design D2, D10, D11). Every key holds a string; an absent key and an empty value read the same in the predicates of
/// <see cref="IConversationStore.TryApplyRescueStepAsync"/>.
/// </summary>
public static class CallbackRescueKeys
{
    /// <summary><c>"true"</c> while the rescue evaluates or owns the original (stamped by the voice bridge on a drop).</summary>
    public const string PendingCallbackEval = "pendingCallbackEval";

    /// <summary>
    /// <c>"true"</c> when the agent's leg of the dropped call ended abnormally, <c>"false"</c> when it ended normally
    /// (stamped by the voice bridge together with <see cref="PendingCallbackEval"/>).
    /// </summary>
    public const string AgentLegAbnormal = "agentLegAbnormal";

    /// <summary><c>"true"</c> once the rescue escalated the original to the supervisor.</summary>
    public const string CallbackStuck = "callbackStuck";

    /// <summary><c>"true"</c> once the worker found the drop worth a rescue (design D10's take step).</summary>
    public const string CallbackRescueTaken = "callbackRescueTaken";

    /// <summary>
    /// The number of rescue calls counted so far for this drop, invariant-culture digits; absent before the first call (read as
    /// 0). A rescue row is saved with the attempt number of its own call, which belongs to the earlier drop: the take step of
    /// the row's own drop resets it to 0 (rescue-callback-follow-ups, design D5).
    /// </summary>
    public const string CallbackAttempts = "callbackAttempts";

    /// <summary>The id of the rescue conversation of the attempt in flight (design D2).</summary>
    public const string DialRescueId = "callbackDialRescueId";

    /// <summary>The AMI action id (= the channel id) of the attempt in flight (design D1, D2).</summary>
    public const string DialActionId = "callbackDialActionId";

    /// <summary>The attempt number of the attempt in flight (design D2).</summary>
    public const string DialAttempt = "callbackDialAttempt";

    /// <summary>When the attempt in flight was persisted, round-trip format (design D2).</summary>
    public const string DialStartedAt = "callbackDialStartedAt";

    /// <summary>When the attempt in flight is decided as <c>no_outcome</c> if nothing arrived, round-trip format (design D2).</summary>
    public const string DialDeadline = "callbackDialDeadline";

    /// <summary>The send state of the attempt in flight: <c>sending</c>, <c>accepted</c> or <c>uncertain</c> (design D2).</summary>
    public const string DialState = "callbackDialState";

    /// <summary>When the next rescue call is due, round-trip format (design D5).</summary>
    public const string NextAttemptAt = "callbackNextAttemptAt";

    /// <summary>When the rescue evaluation started (the drop, or the supervisor re-arm), round-trip format; the grace counts from it.</summary>
    public const string EvalSince = "callbackEvalSince";

    /// <summary>
    /// The instant of the drop the rescue is for, round-trip format, written by the take step (or, for an original an earlier
    /// image took or escalated, by its re-arm); unlike <see cref="EvalSince"/>, a re-arm keeps it. A
    /// conversation of the contact created before it is not the customer being back (rescue-callback-follow-ups, design D1).
    /// When absent, <see cref="EvalSince"/> stands in.
    /// </summary>
    public const string DroppedAt = "callbackDroppedAt";

    /// <summary>
    /// On a rescue row, the normalized number its rescue call dialed (written by the originator before the Originate): the only
    /// number a drop of that call is called back on. The caller id its leg announces is the tenant's own, not the customer's
    /// (rescue-callback-follow-ups, design D12).
    /// </summary>
    public const string RescueDialedNumber = "rescueDialedNumber";

    /// <summary><c>"true"</c> once an answered rescue call reached the origin queue (design D3's answered row).</summary>
    public const string Enqueued = "callbackEnqueued";

    /// <summary>
    /// <c>"true"</c> once the rescue was cancelled because the customer was already back in another open conversation
    /// (design D7), or because a newer drop of the customer superseded it (rescue-callback-follow-ups, design D2).
    /// </summary>
    public const string Cancelled = "callbackCancelled";

    /// <summary>
    /// The keys of the in-flight attempt record (design D2): written together by the persist step, cleared together by a
    /// refund, an outcome, the deadline or an escalation.
    /// </summary>
    public static readonly IReadOnlyList<string> DialRecord =
        [DialRescueId, DialActionId, DialAttempt, DialStartedAt, DialDeadline, DialState];
}

/// <summary>The values of <see cref="CallbackRescueKeys.DialState"/> (design D2's send states).</summary>
public static class CallbackRescueDialState
{
    /// <summary>The attempt is persisted and its dial is being sent (or the process stopped before its result was known).</summary>
    public const string Sending = "sending";

    /// <summary>Asterisk accepted the Originate; the outcome is awaited.</summary>
    public const string Accepted = "accepted";

    /// <summary>The send may have placed a call (design D8); the attempt is counted and awaits an outcome or the deadline.</summary>
    public const string Uncertain = "uncertain";

    /// <summary>Every state of an attempt in flight: what an outcome or the deadline expects.</summary>
    public static readonly IReadOnlyList<string> InFlight = [Sending, Accepted, Uncertain];

    /// <summary>What the send step's result expects: the attempt as the persist step left it.</summary>
    public static readonly IReadOnlyList<string> JustPersisted = [Sending];
}

/// <summary>Which rescue ownership a <see cref="RescueStepExpectation"/> requires of the original.</summary>
public enum RescueOwnership
{
    /// <summary>A worker step: <c>pendingCallbackEval = "true"</c> and no <c>callbackStuck</c> key.</summary>
    Pending = 0,

    /// <summary>The supervisor re-arm: <c>callbackStuck = "true"</c>.</summary>
    Stuck = 1,
}

/// <summary>
/// What a rescue step expects of the original when it writes (design D11): the store applies the step only when every
/// predicate holds on the stored row, in one statement. The row must also be the tenant's, the conversation's and in
/// <see cref="ConversationState.WrapUp"/>.
/// </summary>
public sealed record RescueStepExpectation
{
    /// <summary>The rescue ownership the original must still be under.</summary>
    public required RescueOwnership Ownership { get; init; }

    /// <summary>
    /// When set, the original must not carry <c>callbackRescueTaken = "true"</c> (design D10's take step).
    /// </summary>
    public bool NotTaken { get; init; }

    /// <summary>
    /// The action id of the attempt in flight as the caller read it; empty when no attempt is in flight. Compared with
    /// the stored <see cref="CallbackRescueKeys.DialActionId"/>, an absent key read as empty.
    /// </summary>
    public required string DialActionId { get; init; }

    /// <summary>
    /// The send states the attempt in flight may be in; an empty string in the list stands for no attempt in flight (an
    /// absent <see cref="CallbackRescueKeys.DialState"/>). Must not be empty.
    /// </summary>
    public required IReadOnlyList<string> DialStates { get; init; }

    /// <summary>
    /// When set, the stored <see cref="CallbackRescueKeys.CallbackAttempts"/> must equal it, an absent key read as 0
    /// (the persist step and the <c>voice_unavailable</c> escalation). <see langword="null"/>: not checked.
    /// </summary>
    public int? Attempts { get; init; }

    /// <summary>Throws when the expectation cannot match any row: a null action id, or no dial state allowed.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(DialActionId);
        ArgumentNullException.ThrowIfNull(DialStates);
        if (DialStates.Count == 0)
            throw new ArgumentException("A rescue step must name at least one dial state it expects.", nameof(DialStates));
    }

    /// <summary>The expectation of a worker step on an original with no attempt in flight.</summary>
    public static RescueStepExpectation PendingWithNoAttemptInFlight(int? attempts = null) => new()
    {
        Ownership = RescueOwnership.Pending,
        DialActionId = string.Empty,
        DialStates = [string.Empty],
        Attempts = attempts,
    };
}

/// <summary>
/// What a won rescue step writes (design D11): a patch of the rescue keys (<c>metadata = (metadata - Remove) || Set</c>,
/// every other metadata key kept as stored) and, on a terminal step only, the state.
/// </summary>
public sealed record RescueStepChange
{
    private static readonly IReadOnlyDictionary<string, string> s_noKeys = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The keys written, their values replacing the stored ones. Applied after <see cref="Remove"/>.</summary>
    public IReadOnlyDictionary<string, string> Set { get; init; } = s_noKeys;

    /// <summary>The keys removed.</summary>
    public IReadOnlyList<string> Remove { get; init; } = [];

    /// <summary>
    /// The state a terminal step moves the original to (<c>Resolved</c> or <c>Closed</c>, an edge out of
    /// <see cref="ConversationState.WrapUp"/>); <see langword="null"/> leaves the state, <c>updated_at</c> and
    /// <c>closed_at</c> as stored. Requires <see cref="At"/>.
    /// </summary>
    public ConversationState? NewState { get; init; }

    /// <summary>
    /// The instant a terminal step stamps as <c>updated_at</c>, and as <c>closed_at</c> when the new state is terminal
    /// and none is stored. Ignored without <see cref="NewState"/>.
    /// </summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>Throws when the change cannot be applied: a state that is no edge out of <c>WrapUp</c>, or one without <see cref="At"/>.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Set);
        ArgumentNullException.ThrowIfNull(Remove);
        if (NewState is not { } state)
            return;
        if (!ConversationStateMachine.CanTransition(ConversationState.WrapUp, state))
            throw new ArgumentException($"A rescue step cannot move a WrapUp original to {state}.", nameof(NewState));
        if (At is null)
            throw new ArgumentException("A rescue step that sets the state needs the instant it happens.", nameof(At));
    }
}

/// <summary>
/// What <see cref="IConversationStore.FindOpenOutsideRescueChainAsync"/> found for the contact of a dropped original
/// (rescue-callback-follow-ups, design D1, D2). The values are in precedence order, lowest first, and the stores order by
/// them.
/// </summary>
public enum RescueReturnKind
{
    /// <summary>The customer is back in another conversation: the rescue is cancelled.</summary>
    Returned = 0,

    /// <summary>A newer wrap-up of the customer, ordinary or after an abnormal drop, is not decided yet: the rescue waits.</summary>
    Pending = 1,

    /// <summary>The rescue took or escalated a newer drop of the customer: the older rescue is cancelled in its favour.</summary>
    Superseded = 2,
}

/// <summary>The conversation that decides a rescue before its next call, and how it decides it.</summary>
/// <param name="ConversationId">The other conversation of the contact.</param>
/// <param name="Kind">What that conversation means for the rescue.</param>
public sealed record RescueReturnLookup(EntityId ConversationId, RescueReturnKind Kind);

/// <summary>
/// The rescue conversation a rescue call is placed for (rescue-callback-follows-the-dial-outcome, design D11's removal
/// rule): its marker and the states <see cref="IConversationStore.TryRemoveRescueRowAsync"/> may remove it in.
/// </summary>
public static class CallbackRescueRow
{
    /// <summary>The metadata key that marks a rescue row.</summary>
    public const string DirectionKey = "direction";

    /// <summary>The value of <see cref="DirectionKey"/> on a rescue row (written by the originator).</summary>
    public const string Direction = "callback-rescue";

    /// <summary>
    /// The metadata key on a rescue row that holds the id of the original it rescues (written by the originator); the
    /// rows of one rescue chain are the ones whose value is that original's id.
    /// </summary>
    public const string RescuedFromKey = "rescuedFrom";

    /// <summary>Whether <paramref name="conversation"/> is a rescue row, whatever its state.</summary>
    public static bool IsRescueRow(Conversation conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        return conversation.Metadata.TryGetValue(DirectionKey, out var direction)
            && string.Equals(direction, Direction, StringComparison.Ordinal);
    }

    /// <summary>
    /// The only states a rescue row may be removed in: never offered to an agent (<c>Queued</c>), or left without one
    /// (<c>Abandoned</c>). A row an agent took (<c>Offered</c>, <c>Active</c> and later) is never removed, whoever asks.
    /// </summary>
    public static readonly IReadOnlyList<ConversationState> RemovableStates =
        [ConversationState.Queued, ConversationState.Abandoned];

    /// <summary>
    /// Throws when <paramref name="allowedStates"/> is empty or names a state outside <see cref="RemovableStates"/>.
    /// </summary>
    public static void ValidateRemovableStates(IReadOnlyCollection<ConversationState> allowedStates)
    {
        ArgumentNullException.ThrowIfNull(allowedStates);
        if (allowedStates.Count == 0)
            throw new ArgumentException("A rescue row removal must name at least one state.", nameof(allowedStates));
        foreach (var state in allowedStates)
        {
            if (!RemovableStates.Contains(state))
                throw new ArgumentException($"A rescue row is never removed in state {state}.", nameof(allowedStates));
        }
    }
}
