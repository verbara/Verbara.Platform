using System.Globalization;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// One rescue dial the <see cref="RescueDialOutcomeObserver"/> routes events to (rescue-callback-follows-the-dial-outcome,
/// design D1, D2). Every value comes from the durable attempt record on the original, never from an AMI event: the
/// tenant above all (the event's <c>Tenantid</c> is not read).
/// </summary>
internal sealed record RescueDialEntry
{
    /// <summary>The prefix of a rescue dial's action id and channel id (design D1, as Pro's builder and the supervisor listen).</summary>
    public const string IdPrefix = "rescue-";

    /// <summary>The tenant of the original, taken from the durable record.</summary>
    public required TenantId Tenant { get; init; }

    /// <summary>The original conversation the rescue calls the customer back for.</summary>
    public required EntityId OriginalId { get; init; }

    /// <summary>The rescue conversation of this call.</summary>
    public required EntityId RescueId { get; init; }

    /// <summary>The attempt number of this call (1-based).</summary>
    public required int Attempt { get; init; }

    /// <summary>The AMI action id of the Originate; its <c>OriginateResponse</c> carries it as <c>ActionID</c>.</summary>
    public required string ActionId { get; init; }

    /// <summary>
    /// The pre-assigned channel id of the dialed leg: Asterisk takes it verbatim as the leg's uniqueid (design P9), so the
    /// leg's <c>Hangup</c> carries it as <c>Uniqueid</c>.
    /// </summary>
    public required string ChannelId { get; init; }

    /// <summary>When the attempt was persisted (<c>callbackDialStartedAt</c>); the elapsed-time rule of D3 counts from it.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When the deadline sweep decides the attempt as <c>no_outcome</c> (<c>callbackDialDeadline</c>).</summary>
    public required DateTimeOffset Deadline { get; init; }

    /// <summary>The AMI action-response timeout counted into an attempt's deadline (design D2).</summary>
    public static readonly TimeSpan ActionResponseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// An attempt's deadline (design D2): its persist time + the action-response timeout + the ring timeout +
    /// <c>VoiceRescue:OutcomeMargin</c>.
    /// </summary>
    public static DateTimeOffset DeadlineFor(DateTimeOffset startedAt, TimeSpan outcomeMargin) =>
        startedAt + ActionResponseTimeout + RescueDialClassifier.RingTimeout + outcomeMargin;

    /// <summary>The action id and channel id of a rescue dial: <c>"rescue-" + rescueId</c> (design D1).</summary>
    public static string IdFor(EntityId rescueId) => IdPrefix + rescueId.Value;

    /// <summary>
    /// The rescue row a call's linked id names, or <see langword="null"/> when it names none. A rescue call's linked id is its
    /// pre-assigned channel id (<see cref="IdFor"/>): the prefix and exactly the 32 hex digits <see cref="EntityId.New"/>
    /// writes. The prefix alone is not enough: an Asterisk uniqueid starts with the PBX's <c>systemname</c>, which the
    /// operator chooses, so every call of a PBX named <c>rescue-1</c> has it (rescue-callback-follow-ups, design D12).
    /// </summary>
    public static EntityId? RescueIdOf(string? linkedId)
    {
        const int idLength = 32;
        if (linkedId is null
            || linkedId.Length != IdPrefix.Length + idLength
            || !linkedId.StartsWith(IdPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var id = linkedId[IdPrefix.Length..];
        return Guid.TryParseExact(id, "N", out _) ? EntityId.From(id) : null;
    }

    /// <summary>
    /// The entry of the attempt in flight recorded on an original's metadata (design D2), or <see langword="null"/> when
    /// the record is absent or incomplete. Used by the sweep to rebuild a routing entry after a restart or a lease move.
    /// </summary>
    public static RescueDialEntry? FromRecord(TenantId tenant, EntityId originalId, IReadOnlyDictionary<string, string> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!metadata.TryGetValue(CallbackRescueKeys.DialRescueId, out var rescueId) || string.IsNullOrWhiteSpace(rescueId)
            || !metadata.TryGetValue(CallbackRescueKeys.DialActionId, out var actionId) || string.IsNullOrWhiteSpace(actionId)
            || !metadata.TryGetValue(CallbackRescueKeys.DialAttempt, out var attemptText)
            || !int.TryParse(attemptText, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) || attempt < 1
            || !TryParseInstant(metadata, CallbackRescueKeys.DialStartedAt, out var startedAt)
            || !TryParseInstant(metadata, CallbackRescueKeys.DialDeadline, out var deadline))
        {
            return null;
        }

        return new RescueDialEntry
        {
            Tenant = tenant,
            OriginalId = originalId,
            RescueId = EntityId.From(rescueId),
            Attempt = attempt,
            ActionId = actionId,
            // D1: ActionId = ChannelId, so the record keeps one of them.
            ChannelId = actionId,
            StartedAt = startedAt,
            Deadline = deadline,
        };
    }

    private static bool TryParseInstant(IReadOnlyDictionary<string, string> metadata, string key, out DateTimeOffset value)
    {
        value = default;
        return metadata.TryGetValue(key, out var text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
    }
}

/// <summary>The class of a rescue dial's outcome (design D3).</summary>
internal enum RescueDialOutcomeClass
{
    /// <summary>The customer's phone answered (<c>Reason 4</c>).</summary>
    Answered = 0,

    /// <summary>Busy: retried.</summary>
    Busy = 1,

    /// <summary>No answer (a ring timeout included): retried.</summary>
    NoAnswer = 2,

    /// <summary>Congestion: retried.</summary>
    Congestion = 3,

    /// <summary>Any other failure (an invalid, unreachable or rejected number, an early unknown failure): escalated at once.</summary>
    Undialable = 4,
}

/// <summary>The classified outcome of one rescue dial, handed by the observer to its <see cref="IRescueDialOutcomeSink"/>.</summary>
/// <param name="Entry">The dial, as registered (tenant and ids from the durable record).</param>
/// <param name="Class">The class of design D3.</param>
/// <param name="Reason">The <c>OriginateResponse</c>'s <c>Reason</c>, when it carried a number.</param>
/// <param name="Cause">The dialed leg's Q.850 <c>Hangup</c> cause, when one was read for this dial.</param>
/// <param name="ObservedAt">When the <c>OriginateResponse</c> reached this pod.</param>
internal sealed record RescueDialOutcome(
    RescueDialEntry Entry,
    RescueDialOutcomeClass Class,
    int? Reason,
    int? Cause,
    DateTimeOffset ObservedAt)
{
    /// <summary>The audit vocabulary of the class (design D9's <c>outcome_class</c>).</summary>
    public string ClassName => RescueDialClassifier.NameOf(Class);

    /// <summary>Whether the owner's policy retries this class (busy, no answer, congestion; design D5).</summary>
    public bool IsRetryable => Class is RescueDialOutcomeClass.Busy or RescueDialOutcomeClass.NoAnswer or RescueDialOutcomeClass.Congestion;
}

/// <summary>What applying an observed outcome, or the deadline, did (rescue-callback-follow-ups, design D4, D6).</summary>
internal enum RescueOutcomeStep
{
    /// <summary>The transition on the original was not attempted (its call could not be linked): the attempt is still to be decided.</summary>
    NotReturned = 0,

    /// <summary>Another processor settled the attempt first; this delivery changed nothing on the original.</summary>
    Lost = 1,

    /// <summary>This delivery's transition decided the attempt.</summary>
    Won = 2,
}

/// <summary>An observed outcome the registry still holds because no transition of it has returned (design D4).</summary>
/// <param name="Outcome">The classified outcome.</param>
/// <param name="Expired">Whether the stale bound passed: it then only names what was observed, and no application of it starts.</param>
internal sealed record RescueDecidedOutcome(RescueDialOutcome Outcome, bool Expired);

/// <summary>Receives every classified rescue dial outcome (task 2.4 applies it to the original and the rescue row).</summary>
internal interface IRescueDialOutcomeSink
{
    /// <summary>
    /// Applies one outcome and returns whether the transition on its original returned, won or lost. Called off the AMI event
    /// loop. On <see langword="false"/> or a throw the observer keeps the outcome and delivers it again
    /// (rescue-callback-follow-ups, design D4), so a throw after the transition returned must not leave this method.
    /// </summary>
    Task<bool> OnOutcomeAsync(RescueDialOutcome outcome, CancellationToken ct);
}

/// <summary>
/// A sink that applies nothing, for tests of the dial path alone. The host registers <see cref="CallbackRescueOutcomeApplier"/>
/// (rescue-callback-follows-the-dial-outcome task 2.3).
/// </summary>
internal sealed class UnappliedRescueDialOutcomeSink : IRescueDialOutcomeSink
{
    public Task<bool> OnOutcomeAsync(RescueDialOutcome outcome, CancellationToken ct) => Task.FromResult(true);
}

/// <summary>
/// The classification of design D3 (Platform/ADR-0054 §3), pure. In order: (1) <c>Reason 4</c> answered, <c>5</c> busy,
/// <c>8</c> congestion; (2) otherwise a dialed-leg cause with a named class decides, at any elapsed time; (3) otherwise
/// <c>Reason</c> 0, 1 or 3 at or after the ring timeout is no answer (Pro's <c>CallOutcomeObserver.ClassifyReason</c>
/// rule), before it undialable, and any other reason undialable.
/// </summary>
internal static class RescueDialClassifier
{
    /// <summary>The ring timeout every rescue Originate carries (design D2, D3).</summary>
    public static readonly TimeSpan RingTimeout = TimeSpan.FromSeconds(30);

    public const int ReasonNoAnswer = 3;
    public const int ReasonAnswered = 4;
    public const int ReasonBusy = 5;
    public const int ReasonCongestion = 8;

    /// <summary>
    /// The class a Q.850 cause names, or <see langword="null"/> for a cause with no class of its own (16 normal clearing,
    /// 26 answered elsewhere, 27, 31, 102, 127 and any other), which leaves the decision to rule 3.
    /// </summary>
    public static RescueDialOutcomeClass? ClassOfCause(int cause) => cause switch
    {
        17 => RescueDialOutcomeClass.Busy,
        18 or 19 => RescueDialOutcomeClass.NoAnswer,
        34 or 38 or 41 or 42 => RescueDialOutcomeClass.Congestion,
        1 or 3 or 21 or 22 or 28 => RescueDialOutcomeClass.Undialable,
        _ => null,
    };

    /// <summary>
    /// Whether a response waits for the dialed leg's cause before it is classed: a failure with <c>Reason</c> 0, 1 or 3
    /// (under PJSIP every SIP final failure arrives as <c>Reason 0</c>, design P4; a ring timeout reported as
    /// <c>Reason 3</c> waits too, so its cause 19 names no answer by rule 2 instead of resting on the elapsed-time margin:
    /// design D3 amendment 2026-12-23). Any other reason decides at once with whatever cause is stored.
    /// </summary>
    public static bool WaitsForCause(bool success, int? reason) => !success && reason is 0 or 1 or ReasonNoAnswer;

    /// <summary>Classes a dial outcome; <paramref name="elapsed"/> is the response's arrival minus the attempt's persist.</summary>
    public static RescueDialOutcomeClass Classify(bool success, int? reason, int? cause, TimeSpan elapsed)
    {
        if (success || reason == ReasonAnswered)
            return RescueDialOutcomeClass.Answered;
        if (reason == ReasonBusy)
            return RescueDialOutcomeClass.Busy;
        if (reason == ReasonCongestion)
            return RescueDialOutcomeClass.Congestion;
        if (cause is { } known && ClassOfCause(known) is { } named)
            return named;
        if (reason is 0 or 1 or ReasonNoAnswer)
            return elapsed >= RingTimeout ? RescueDialOutcomeClass.NoAnswer : RescueDialOutcomeClass.Undialable;
        return RescueDialOutcomeClass.Undialable;
    }

    /// <summary>The audit name of a class: <c>answered</c>, <c>busy</c>, <c>no_answer</c>, <c>congestion</c>, <c>undialable</c>.</summary>
    public static string NameOf(RescueDialOutcomeClass outcomeClass) => outcomeClass switch
    {
        RescueDialOutcomeClass.Answered => "answered",
        RescueDialOutcomeClass.Busy => "busy",
        RescueDialOutcomeClass.NoAnswer => "no_answer",
        RescueDialOutcomeClass.Congestion => "congestion",
        RescueDialOutcomeClass.Undialable => "undialable",
        _ => throw new ArgumentOutOfRangeException(nameof(outcomeClass), outcomeClass, "unknown rescue dial outcome class"),
    };
}
