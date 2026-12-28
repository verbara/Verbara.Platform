using Verbara.Platform.Api.Services.OutboundTrunk;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.Dialer.Execution;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Everything a rescue dial needs, as <see cref="ICallbackOriginator.ResolveRescueDialAsync"/> resolved it from Platform
/// configuration (rescue-callback-follows-the-dial-outcome, design D1). <see cref="ICallbackOriginator.SendRescueDialAsync"/>
/// dials exactly this plan and never resolves again: a trunk edited between the two steps is dialed as resolved.
/// </summary>
internal sealed record RescueDialPlan
{
    /// <summary>The tenant of the original.</summary>
    public required TenantId Tenant { get; init; }

    /// <summary>The original conversation the rescue calls the customer back for.</summary>
    public required EntityId OriginalId { get; init; }

    /// <summary>The customer's number, normalized.</summary>
    public required string DialNumber { get; init; }

    /// <summary>The <c>[stasis-queue]</c> <c>QUEUE_NAME</c> of the origin queue: <c>"{tenant}-{queue.Name}"</c>.</summary>
    public required string AsteriskQueue { get; init; }

    /// <summary>The trunk the dial goes out on.</summary>
    public required DialableTrunkTarget Target { get; init; }

    /// <summary>The tenant's outbound caller id; empty presents the dialplan or trunk default.</summary>
    public required string CallerId { get; init; }

    /// <summary>Whether the origin queue surveys its callers, so the call carries the CSAT mark.</summary>
    public required bool CsatMark { get; init; }
}

/// <summary>Why a rescue cannot be dialed at all (design D1); the worker escalates it with no attempt persisted.</summary>
internal enum RescueDialNotDialable
{
    /// <summary>The number normalizes to nothing, or the origin queue does not exist.</summary>
    NoNumberOrQueue = 0,

    /// <summary>No outbound trunk is configured, or the configured one has no dialable host.</summary>
    NoTrunk = 1,
}

/// <summary>The answer of the resolve step: a dial plan, or a not-dialable reason. It writes nothing.</summary>
internal sealed record RescueDialResolution
{
    private RescueDialResolution(RescueDialPlan? plan, RescueDialNotDialable? notDialable)
    {
        Plan = plan;
        NotDialable = notDialable;
    }

    /// <summary>The plan to dial, or <see langword="null"/> when the rescue cannot be dialed.</summary>
    public RescueDialPlan? Plan { get; }

    /// <summary>Why the rescue cannot be dialed, or <see langword="null"/> when there is a plan.</summary>
    public RescueDialNotDialable? NotDialable { get; }

    /// <summary>The escalation reason of design D9 for a not-dialable rescue: <c>no_number_or_queue</c> or <c>no_trunk</c>.</summary>
    public string? EscalationReason => NotDialable switch
    {
        RescueDialNotDialable.NoNumberOrQueue => "no_number_or_queue",
        RescueDialNotDialable.NoTrunk => "no_trunk",
        _ => null,
    };

    public static RescueDialResolution Dialable(RescueDialPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new(plan, null);
    }

    public static RescueDialResolution Refused(RescueDialNotDialable reason) => new(null, reason);
}

/// <summary>The send states of design D2 an attempt can leave the send step in.</summary>
internal enum RescueDialSendState
{
    /// <summary>Asterisk accepted the Originate; the outcome is the observer's.</summary>
    Accepted = 0,

    /// <summary>Definitely never sent (design D8's unsent column): no call can exist, the attempt is refunded.</summary>
    Unsent = 1,

    /// <summary>The call may exist: the attempt is counted, the row and the routing entry are kept until an outcome or the deadline.</summary>
    Uncertain = 2,

    /// <summary>Asterisk answered the action with an error (no skip reason): no call, the attempt is counted.</summary>
    Refused = 3,
}

/// <summary>What the send step did with one attempt.</summary>
/// <param name="State">The D2 send state.</param>
/// <param name="SkipReason">Pro's skip reason, when the executor returned one.</param>
/// <param name="Error">The executor's error message or the exception's message, when the dial was not accepted.</param>
internal sealed record RescueDialSendResult(RescueDialSendState State, OriginateSkipReason? SkipReason = null, string? Error = null);

/// <summary>
/// Design D8's table of Pro's skip reasons (Pro <c>2.36.0-pro</c>): only a definitely-unsent result gives its attempt back.
/// </summary>
internal static class RescueDialSkipReasons
{
    /// <summary>
    /// The send state the table names for a skip reason, or <see langword="null"/> for a member it does not name (a later
    /// Pro). The guard test fails when a Pro bump adds a member this switch does not name.
    /// </summary>
    public static RescueDialSendState? NamedStateOf(OriginateSkipReason reason) => reason switch
    {
        OriginateSkipReason.LicenseBlocked => RescueDialSendState.Unsent,
        OriginateSkipReason.TrunkUnhealthy => RescueDialSendState.Unsent,
        OriginateSkipReason.CircuitBreakerOpen => RescueDialSendState.Unsent,
        OriginateSkipReason.FailedAfterWrite => RescueDialSendState.Uncertain,
        _ => null,
    };

    /// <summary>The send state of a skip reason; a reason the table does not name may have placed a call: uncertain.</summary>
    public static RescueDialSendState StateOf(OriginateSkipReason reason) => NamedStateOf(reason) ?? RescueDialSendState.Uncertain;
}

/// <summary>
/// Where the send step registers a rescue dial before sending it (design D1, D2): <see cref="RescueDialOutcomeObserver"/>.
/// </summary>
internal interface IRescueDialRegistry
{
    /// <summary>Registers <paramref name="entry"/>, then runs <paramref name="send"/> and returns what it returns.</summary>
    Task<TResult> DialAsync<TResult>(RescueDialEntry entry, Func<CancellationToken, Task<TResult>> send, CancellationToken ct);

    /// <summary>Drops the entry of a dial that is known to have placed no call.</summary>
    void Forget(string actionId);

    /// <summary>
    /// Registers the entry of the attempt in flight recorded on an original (design D2), when this pod has none for it:
    /// the sweep's rebuild after a restart or a lease move. Returns whether a new entry was registered.
    /// </summary>
    bool RegisterFromRecord(TenantId tenant, EntityId originalId, IReadOnlyDictionary<string, string> metadata);

    /// <summary>
    /// The outcome observed for the action id that no transition has returned for yet, or <see langword="null"/>. Past the
    /// deadline's stale bound at <paramref name="now"/> it is marked expired. The entry is never removed here: the caller
    /// forgets it once it settled the attempt (rescue-callback-follow-ups, design D4).
    /// </summary>
    RescueDecidedOutcome? TryGetDecided(string actionId, DateTimeOffset now);

    /// <summary>
    /// Every observed failure (never an answer) that no transition has returned for yet, expired or not: the sweep cleans up
    /// after the ones whose original it no longer lists (rescue-callback-follow-ups, audit round 7).
    /// </summary>
    IReadOnlyList<RescueDialEntry> ListUnappliedFailures();
}

/// <summary>What is known of a rescue call at its attempt's deadline (rescue-callback-follow-ups, design D6).</summary>
internal enum RescueCallState
{
    /// <summary>There is no call, or it ended.</summary>
    Gone = 0,

    /// <summary>
    /// No answer is proved: the dialed leg exists and nobody answered it yet, or Asterisk could not say and this pod holds a
    /// session of the call that has not ended.
    /// </summary>
    Unanswered = 1,

    /// <summary>The customer answered and the call is up.</summary>
    Answered = 2,
}

/// <summary>What became of a rescue call, asked at an attempt's deadline (rescue-callback-follow-ups, design D6).</summary>
internal interface IRescueCallLiveness
{
    /// <summary>
    /// The state of the call. <paramref name="linkedId"/> is the rescue row's linked id, <see langword="null"/> or empty
    /// when the row is unlinked; <paramref name="channelId"/> is the dialed leg's pre-assigned channel id, which Asterisk is
    /// asked about. A cancelled <paramref name="ct"/> throws: it is not an answer.
    /// </summary>
    Task<RescueCallState> GetCallStateAsync(string? linkedId, string channelId, CancellationToken ct);
}
