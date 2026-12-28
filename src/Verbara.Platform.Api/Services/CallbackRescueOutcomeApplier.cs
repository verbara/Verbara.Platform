using System.Globalization;
using Microsoft.Extensions.Options;
using Verbara.Platform.Audit;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Applies what decides a rescue attempt to the original conversation (rescue-callback-follows-the-dial-outcome, design
/// D2, D3, D5, D9, D11; Platform/ADR-0054 §2-§4, §7): the outcome the <see cref="RescueDialOutcomeObserver"/> classed, the
/// deadline the <see cref="CallbackRescueWorker"/> reached, and the worker's escalations. Every change to the original is
/// one <see cref="IConversationStore.TryApplyRescueStepAsync"/> transition keyed by the tenant, the conversation and the
/// attempt's action id; only the winner audits, publishes, schedules or escalates. The rescue row is removed only through
/// <see cref="IConversationStore.TryRemoveRescueRowAsync"/> and the removal is repeated once after
/// <see cref="VoiceRescueOptions.RowSettle"/> (a bridge save that loaded the row before the removal re-creates it).
/// <list type="bullet">
///   <item>answered → the rescue row linked to its call first (rescue-callback-follow-ups, design D6), then marker cleared,
///   <c>callbackEnqueued</c>, original resolved, <c>conversation.callback.enqueued</c>; a call that could not be linked
///   decides nothing yet;</item>
///   <item>busy, no answer, congestion → <c>conversation.callback.failed</c>, and the next call scheduled after
///   <see cref="VoiceRescueOptions.RetryDelays"/> while the tenant's cap allows one, else escalated <c>max_attempts</c>;</item>
///   <item>undialable → <c>conversation.callback.failed</c>, escalated <c>undialable</c>;</item>
///   <item>the customer already back in another open conversation (design D7) → marker cleared, <c>callbackCancelled</c>,
///   original resolved, <c>conversation.callback.cancelled</c> naming that conversation, reason <c>returned</c>; the same
///   for a newer drop of the customer, reason <c>superseded</c> (rescue-callback-follow-ups, design D1, D2);</item>
///   <item>no outcome by the deadline → answered when an agent took the row or Asterisk reports the dialed leg <c>Up</c> (the
///   row linked first, as above; rescue-callback-follow-ups, design D6); undecided until the stale bound while the leg exists
///   and nobody answered it; else <c>conversation.callback.failed</c> (<c>no_outcome</c>) and escalated
///   <c>no_outcome</c>.</item>
/// </list>
/// </summary>
internal sealed partial class CallbackRescueOutcomeApplier : IRescueDialOutcomeSink, IDisposable
{
    /// <summary>The hard ceiling of rescue calls, whatever the tenant's retries (design D5).</summary>
    public const int MaxCallbackAttempts = 3;

    /// <summary>The audit class of an attempt decided by its deadline (design D3).</summary>
    public const string NoOutcomeClass = "no_outcome";

    /// <summary>The audit reason of a rescue cancelled because the customer is back (rescue-callback-follow-ups, design D1).</summary>
    public const string ReturnedReason = "returned";

    /// <summary>The audit reason of a rescue cancelled in favour of a newer drop of the customer (rescue-callback-follow-ups, design D2).</summary>
    public const string SupersededReason = "superseded";

    /// <summary>The retries of a tenant with no auth-config row: the column default (design D5).</summary>
    public const int DefaultMaxRetries = 2;

    private static readonly ConversationState[] s_observedFailureRowStates = [ConversationState.Queued, ConversationState.Abandoned];
    private static readonly ConversationState[] s_deadlineRowStates = [ConversationState.Queued];

    private readonly IConversationStore _conversations;
    private readonly ITenantAuthConfigStore _authConfig;
    private readonly IAuditService _audit;
    private readonly PlatformEventBus _eventBus;
    private readonly IRescueCallLiveness _calls;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private readonly TimeSpan _rowSettle;
    private readonly ILogger<CallbackRescueOutcomeApplier> _logger;
    private readonly Lock _gate = new();
    private readonly List<SettleRepeat> _settles = [];
    private readonly List<Task> _running = [];
    private bool _disposed;

    public CallbackRescueOutcomeApplier(
        IConversationStore conversations,
        ITenantAuthConfigStore authConfig,
        IAuditService audit,
        PlatformEventBus eventBus,
        IRescueCallLiveness calls,
        IOptions<VoiceRescueOptions> options,
        TimeProvider time,
        ILogger<CallbackRescueOutcomeApplier> logger)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        ArgumentNullException.ThrowIfNull(authConfig);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(eventBus);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _conversations = conversations;
        _authConfig = authConfig;
        _audit = audit;
        _eventBus = eventBus;
        _calls = calls;
        _time = time;
        _retryDelays = options.Value.RetryDelays;
        _rowSettle = options.Value.RowSettle;
        _logger = logger;
    }

    /// <summary>
    /// The number of calls a tenant's rescue may place: 1 + its retries (0, 1 or 2), never more than
    /// <see cref="MaxCallbackAttempts"/> (design D5).
    /// </summary>
    public static int CapFor(int maxRetries) => Math.Min(MaxCallbackAttempts, 1 + Math.Clamp(maxRetries, 0, MaxCallbackAttempts - 1));

    /// <summary>The tenant's call cap, read through the tenant auth config (a tenant with no row gets the default 2 retries).</summary>
    public async Task<int> CapForTenantAsync(TenantId tenant, CancellationToken ct)
    {
        var config = await _authConfig.GetAsync(tenant.Value, ct).ConfigureAwait(false);
        return CapFor(config?.VoiceCallbackMaxRetries ?? DefaultMaxRetries);
    }

    /// <inheritdoc />
    public async Task<bool> OnOutcomeAsync(RescueDialOutcome outcome, CancellationToken ct) =>
        await ApplyOutcomeAsync(outcome, ct).ConfigureAwait(false) != RescueOutcomeStep.NotReturned;

    /// <summary>
    /// Applies an outcome the observer classed. A failure it observed removes the rescue row whether its transition won or
    /// lost (an action has one <c>OriginateResponse</c>, so no answered outcome exists for that attempt; design D11), and
    /// only once that transition returned (rescue-callback-follow-ups, design D4): on a throw the attempt is undecided and
    /// the row stays. It does not check the stale bound, which its callers read before they start it. A late application is
    /// safe because the transition expects <see cref="InFlight"/> of this attempt: it changes nothing on the original once a
    /// person ended it, the sweep escalated it or another call was dialed. The rescue row can still be linked or removed.
    /// </summary>
    public async Task<RescueOutcomeStep> ApplyOutcomeAsync(RescueDialOutcome outcome, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var entry = outcome.Entry;
        if (outcome.Class == RescueDialOutcomeClass.Answered)
            return await ApplyLinkedAnswerAsync(entry, ct).ConfigureAwait(false);

        var won = await ApplyFailureAsync(
            entry.Tenant, entry.OriginalId, entry.ActionId, entry.Attempt, outcome.ClassName, outcome.IsRetryable,
            outcome.IsRetryable ? "max_attempts" : "undialable", outcome.Reason, outcome.Cause, observedOutcome: null, keptRow: null, ct)
            .ConfigureAwait(false);
        await RemoveRowAsync(entry.Tenant, entry.RescueId, s_observedFailureRowStates, requireUnlinked: false).ConfigureAwait(false);
        return won ? RescueOutcomeStep.Won : RescueOutcomeStep.Lost;
    }

    /// <summary>
    /// Removes the rescue row of a failed dial whose original left WrapUp (a person closed or resolved it) before the outcome
    /// could be written, or whose attempt its deadline settled: an observed failure proves nobody is on that call.
    /// </summary>
    public Task RemoveFailedRowAsync(RescueDialEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return RemoveRowAsync(entry.Tenant, entry.RescueId, s_observedFailureRowStates, requireUnlinked: false);
    }

    /// <summary>
    /// Resolves the original of an answered call only once the call is tracked by a conversation (rescue-callback-follow-ups,
    /// design D6, "Link before resolve"): the rescue row, or another one that already holds it, which leaves the rescue row an
    /// orphan, removed after a won transition. A row that is gone was settled by another processor, so nothing is applied.
    /// </summary>
    private async Task<RescueOutcomeStep> ApplyLinkedAnswerAsync(RescueDialEntry entry, CancellationToken ct)
    {
        var (link, holder) = await EnsureRowLinkedAsync(entry, ct).ConfigureAwait(false);
        if (link == RowLink.NotLinked)
            return RescueOutcomeStep.NotReturned;
        if (link == RowLink.Gone)
            return RescueOutcomeStep.Lost;
        return await ApplyTrackedAnswerAsync(entry, holder, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The answered transition of a call a conversation tracks: the rescue row, or <paramref name="holder"/>, and then a won
    /// transition removes the rescue row, an orphan.
    /// </summary>
    private async Task<RescueOutcomeStep> ApplyTrackedAnswerAsync(RescueDialEntry entry, EntityId? holder, CancellationToken ct)
    {
        if (!await ApplyAnsweredAsync(entry.Tenant, entry.OriginalId, entry.ActionId, entry.Attempt, ct).ConfigureAwait(false))
            return RescueOutcomeStep.Lost;

        if (holder is { } other)
        {
            LogCallHeldElsewhere(entry.RescueId.Value, other.Value);
            await RemoveRowAsync(entry.Tenant, entry.RescueId, s_deadlineRowStates, requireUnlinked: true).ConfigureAwait(false);
        }

        return RescueOutcomeStep.Won;
    }

    /// <summary>
    /// The deadline of the attempt <paramref name="entry"/> passed with no outcome applied (design D2; rescue-callback-follow-ups,
    /// design D6): the attempt is answered when its rescue row was taken by an agent, or when the dialed leg was answered and its
    /// call is tracked by a conversation (<see cref="EnsureRowLinkedAsync"/>). While that link fails, while the leg exists and
    /// nobody answered it, or while Asterisk cannot say and this pod's session of the call has not ended, the attempt is left
    /// undecided (<see cref="RescueOutcomeStep.NotReturned"/>) for a later sweep, until the stale bound; past it the original is escalated and the row kept, named in the audit as <c>rescue_conversation</c>.
    /// Otherwise it is a <c>no_outcome</c> failure, escalated, and only when this transition won is a still <c>Queued</c>,
    /// unlinked row removed.
    /// </summary>
    public Task<RescueOutcomeStep> ApplyDeadlineAsync(RescueDialEntry entry, CancellationToken ct) =>
        ApplyDeadlineAsync(entry, expired: null, decidedSince: null, ct);

    /// <summary>
    /// The same decision when this pod still holds <paramref name="expired"/>, an outcome it observed and could not apply
    /// within the stale bound: an answered one is named in the escalation as <c>observed_outcome</c>
    /// (rescue-callback-follow-ups, design D6), so the supervisor knows the customer answered. A failed one proves nobody is on
    /// the call: nothing is asked about it, the attempt is escalated, and its row is removed as
    /// <see cref="ApplyOutcomeAsync"/> does, linked or not, once the transition returned.
    /// </summary>
    /// <param name="entry">The attempt in flight.</param>
    /// <param name="expired">The expired outcome this pod held when the sweep looked.</param>
    /// <param name="decidedSince">
    /// What this pod holds of the attempt's outcome when it is called: read again once the leg is found gone, because a leg that
    /// ends while Asterisk is asked has its outcome decided meanwhile. That outcome is applied instead of <c>no_outcome</c>, under
    /// the same expectation as its own delivery, so only one of them wins. One decided later still is missed (design, Risks).
    /// </param>
    /// <param name="ct">The sweep's cancellation.</param>
    public async Task<RescueOutcomeStep> ApplyDeadlineAsync(
        RescueDialEntry entry, RescueDialOutcome? expired, Func<RescueDecidedOutcome?>? decidedSince, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var row = await _conversations.GetByIdAsync(entry.Tenant, entry.RescueId, ct).ConfigureAwait(false);
        if (row is not null && IsTakenByAnAgent(row))
            return await ApplyTrackedAnswerAsync(entry, holder: null, ct).ConfigureAwait(false);

        var observedFailure = expired is { Class: not RescueDialOutcomeClass.Answered };
        var state = row is null || observedFailure
            ? RescueCallState.Gone
            : await _calls.GetCallStateAsync(row.VoiceLinkedId, entry.ChannelId, ct).ConfigureAwait(false);
        if (state == RescueCallState.Gone && !observedFailure && decidedSince?.Invoke() is { } late)
        {
            if (!late.Expired)
                return await ApplyOutcomeAsync(late.Outcome, ct).ConfigureAwait(false);
            expired = late.Outcome;
            observedFailure = expired is { Class: not RescueDialOutcomeClass.Answered };
        }

        var keepRow = false;
        if (state == RescueCallState.Unanswered)
        {
            if (!RescueDialOutcomeObserver.IsPastStaleBound(entry, _time.GetUtcNow()))
                return RescueOutcomeStep.NotReturned;
            keepRow = true;   // the customer may still answer, or already wait in the queue: the call needs its row
        }
        else if (state == RescueCallState.Answered)
        {
            var (link, holder) = string.IsNullOrEmpty(row!.VoiceLinkedId)
                ? await EnsureRowLinkedAsync(entry, ct).ConfigureAwait(false)
                : (RowLink.Linked, null);
            if (link is RowLink.Linked or RowLink.HeldElsewhere)
                return await ApplyTrackedAnswerAsync(entry, holder, ct).ConfigureAwait(false);
            if (link == RowLink.NotLinked)
            {
                if (!RescueDialOutcomeObserver.IsPastStaleBound(entry, _time.GetUtcNow()))
                    return RescueOutcomeStep.NotReturned;
                keepRow = true;   // the customer may still wait in the queue: an agent can take the row, so it is never removed
            }
        }

        var won = await ApplyFailureAsync(
            entry.Tenant, entry.OriginalId, entry.ActionId, entry.Attempt, NoOutcomeClass, retryable: false,
            escalationReason: NoOutcomeClass, reason: null, cause: null,
            observedOutcome: !keepRow && expired is { Class: RescueDialOutcomeClass.Answered } ? expired.ClassName : null,
            keptRow: keepRow ? entry.RescueId : null, ct).ConfigureAwait(false);
        if (observedFailure)
            await RemoveFailedRowAsync(entry).ConfigureAwait(false);
        else if (won && !keepRow && row is { State: ConversationState.Queued } && string.IsNullOrEmpty(row.VoiceLinkedId))
            await RemoveRowAsync(entry.Tenant, entry.RescueId, s_deadlineRowStates, requireUnlinked: true).ConfigureAwait(false);
        return won ? RescueOutcomeStep.Won : RescueOutcomeStep.Lost;
    }

    /// <summary>
    /// Escalates the original to the supervisor (<c>callbackStuck</c>, marker and in-flight record cleared) from the state
    /// <paramref name="expected"/> names, auditing <c>conversation.callback.escalated</c> with <paramref name="reason"/> only
    /// when this transition won.
    /// </summary>
    public async Task<bool> EscalateAsync(
        TenantId tenant, EntityId originalId, RescueStepExpectation expected, int attempts, string reason, CancellationToken ct)
    {
        var original = await _conversations.GetByIdAsync(tenant, originalId, ct).ConfigureAwait(false);
        var won = await _conversations.TryApplyRescueStepAsync(tenant, originalId, expected, EscalateChange, ct).ConfigureAwait(false);
        if (!won)
            return false;

        await AuditEscalatedAsync(tenant, originalId, original, attempts, reason, observedOutcome: null, keptRow: null, ct).ConfigureAwait(false);
        LogEscalated(originalId.Value, tenant.Value, attempts, reason);
        return true;
    }

    /// <summary>
    /// Cancels the rescue in favour of <paramref name="otherConversationId"/>, where the customer is already back
    /// (<see cref="ReturnedReason"/>, design D7) or which is a newer drop of theirs (<see cref="SupersededReason"/>): the
    /// marker and the next due time cleared, <c>callbackCancelled</c>, the original resolved, from the state
    /// <paramref name="expected"/> names (no attempt in flight). Only when this transition won does it publish the state
    /// change and audit <c>conversation.callback.cancelled</c> naming the other conversation and <paramref name="reason"/>.
    /// </summary>
    public async Task<bool> CancelAsync(
        TenantId tenant, EntityId originalId, RescueStepExpectation expected, int attempts, EntityId otherConversationId,
        string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var target = ResolvedTarget;
        var original = await _conversations.GetByIdAsync(tenant, originalId, ct).ConfigureAwait(false);
        var won = await _conversations.TryApplyRescueStepAsync(tenant, originalId, expected, new RescueStepChange
        {
            Set = new Dictionary<string, string>(StringComparer.Ordinal) { [CallbackRescueKeys.Cancelled] = "true" },
            Remove = [CallbackRescueKeys.PendingCallbackEval, CallbackRescueKeys.NextAttemptAt, .. CallbackRescueKeys.DialRecord],
            NewState = target,
            At = _time.GetUtcNow(),
        }, ct).ConfigureAwait(false);
        if (!won)
            return false;

        PublishDecided(tenant, originalId, target);
        await WriteAuditAsync(tenant, originalId, "conversation.callback.cancelled", "info", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["former_agent"] = FormerAgent(original),
            ["attempts"] = attempts.ToString(CultureInfo.InvariantCulture),
            ["other_conversation"] = otherConversationId.Value,
            ["reason"] = reason,
        }, ct).ConfigureAwait(false);
        LogCancelled(originalId.Value, tenant.Value, otherConversationId.Value, attempts, reason);
        return true;
    }

    /// <summary>
    /// Completes when every row removal started so far has run: the causal signal a test awaits after it advanced time
    /// past <see cref="VoiceRescueOptions.RowSettle"/>. A settle repeat whose time has not come yet is not waited for.
    /// </summary>
    internal async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_gate)
                running = [.. _running.Where(static t => !t.IsCompleted)];
            if (running.Length == 0)
                return;
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    private static RescueStepExpectation InFlight(string actionId) => new()
    {
        Ownership = RescueOwnership.Pending,
        DialActionId = actionId,
        DialStates = CallbackRescueDialState.InFlight,
    };

    private static RescueStepChange EscalateChange { get; } = new()
    {
        Set = new Dictionary<string, string>(StringComparer.Ordinal) { [CallbackRescueKeys.CallbackStuck] = "true" },
        Remove = [CallbackRescueKeys.PendingCallbackEval, CallbackRescueKeys.NextAttemptAt, .. CallbackRescueKeys.DialRecord],
    };

    /// <summary>The state a rescue that ends for the customer moves the original to: Resolved, or Closed where no such edge exists.</summary>
    private static ConversationState ResolvedTarget =>
        ConversationStateMachine.CanTransition(ConversationState.WrapUp, ConversationState.Resolved)
            ? ConversationState.Resolved
            : ConversationState.Closed;

    private async Task<bool> ApplyAnsweredAsync(TenantId tenant, EntityId originalId, string actionId, int attempt, CancellationToken ct)
    {
        var target = ResolvedTarget;
        var original = await _conversations.GetByIdAsync(tenant, originalId, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var won = await _conversations.TryApplyRescueStepAsync(tenant, originalId, InFlight(actionId), new RescueStepChange
        {
            Set = new Dictionary<string, string>(StringComparer.Ordinal) { [CallbackRescueKeys.Enqueued] = "true" },
            Remove = [CallbackRescueKeys.PendingCallbackEval, CallbackRescueKeys.NextAttemptAt, .. CallbackRescueKeys.DialRecord],
            NewState = target,
            At = now,
        }, ct).ConfigureAwait(false);
        if (!won)
            return false;

        PublishDecided(tenant, originalId, target);
        await WriteAuditAsync(tenant, originalId, "conversation.callback.enqueued", "info", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["former_agent"] = FormerAgent(original),
            ["attempt"] = attempt.ToString(CultureInfo.InvariantCulture),
        }, ct).ConfigureAwait(false);
        LogEnqueued(originalId.Value, tenant.Value, attempt);
        return true;
    }

    /// <summary>
    /// Publishes the state change of an original a won transition ended. The step is decided: a subscriber's failure must
    /// neither lose its audit nor look like an outcome that was not applied, so it is logged and never thrown.
    /// </summary>
    private void PublishDecided(TenantId tenant, EntityId originalId, ConversationState target)
    {
        try
        {
            _eventBus.Publish(new ConversationStateChangedEvent(
                tenant.Value, originalId.Value, nameof(ConversationState.WrapUp), target.ToString()));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogPublishFailed(originalId.Value, ex);
        }
    }

    private async Task<bool> ApplyFailureAsync(
        TenantId tenant, EntityId originalId, string actionId, int attempt, string outcomeClass, bool retryable,
        string escalationReason, int? reason, int? cause, string? observedOutcome, EntityId? keptRow, CancellationToken ct)
    {
        var cap = await CapForTenantAsync(tenant, ct).ConfigureAwait(false);
        var schedule = retryable && attempt < cap;
        var original = await _conversations.GetByIdAsync(tenant, originalId, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var change = schedule
            ? new RescueStepChange
            {
                Set = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [CallbackRescueKeys.NextAttemptAt] = (now + DelayAfter(attempt)).ToString("O", CultureInfo.InvariantCulture),
                },
                Remove = CallbackRescueKeys.DialRecord,
            }
            : EscalateChange;
        var won = await _conversations.TryApplyRescueStepAsync(tenant, originalId, InFlight(actionId), change, ct).ConfigureAwait(false);
        if (!won)
            return false;

        var failed = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["former_agent"] = FormerAgent(original),
            ["attempt"] = attempt.ToString(CultureInfo.InvariantCulture),
            ["outcome_class"] = outcomeClass,
        };
        if (reason is { } r)
            failed["reason"] = r.ToString(CultureInfo.InvariantCulture);
        if (cause is { } c)
            failed["cause"] = c.ToString(CultureInfo.InvariantCulture);
        await WriteAuditAsync(tenant, originalId, "conversation.callback.failed", "warning", failed, ct).ConfigureAwait(false);
        LogFailed(originalId.Value, tenant.Value, attempt, outcomeClass);

        if (!schedule)
        {
            await AuditEscalatedAsync(tenant, originalId, original, attempt, escalationReason, observedOutcome, keptRow, ct).ConfigureAwait(false);
            LogEscalated(originalId.Value, tenant.Value, attempt, escalationReason);
        }

        return true;
    }

    /// <summary>The delay before the call after <paramref name="attempt"/> (design D5: index 0 before call 2, 1 before call 3).</summary>
    private TimeSpan DelayAfter(int attempt) => _retryDelays[Math.Clamp(attempt - 1, 0, _retryDelays.Count - 1)];

    private static bool IsTakenByAnAgent(Conversation row) =>
        row.State is ConversationState.Active or ConversationState.WrapUp or ConversationState.Resolved or ConversationState.Closed
        || row.Owner is { Kind: ConversationOwnerKind.Agent };

    private static string FormerAgent(Conversation? original) =>
        original?.Owner?.OwnerId is { } ownerId ? ownerId.Value : "";

    /// <summary>Removes the rescue row now and once more after <see cref="VoiceRescueOptions.RowSettle"/> (design D11).</summary>
    private async Task RemoveRowAsync(TenantId tenant, EntityId rescueId, ConversationState[] states, bool requireUnlinked)
    {
        await TryRemoveRowAsync(tenant, rescueId, states, requireUnlinked, settleRepeat: false).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed)
                return;
            var repeat = new SettleRepeat(this, tenant, rescueId, states, requireUnlinked);
            _settles.Add(repeat);
            repeat.Timer = _time.CreateTimer(static state => ((SettleRepeat)state!).Fire(), repeat, _rowSettle, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Which conversation tracks an answered rescue call (rescue-callback-follow-ups, design D6).</summary>
    private enum RowLink
    {
        /// <summary>None yet: the link write failed. Nothing may resolve the original in this pass.</summary>
        NotLinked = 0,

        /// <summary>The rescue row, linked now or before.</summary>
        Linked = 1,

        /// <summary>Another conversation of the tenant; the rescue row stays unlinked.</summary>
        HeldElsewhere = 2,

        /// <summary>None, and the rescue row no longer exists: another processor settled the attempt.</summary>
        Gone = 3,
    }

    /// <summary>
    /// Links the answered rescue row to its call: an originated channel's linked id is its own uniqueid, which is the
    /// pre-assigned <see cref="RescueDialEntry.ChannelId"/>. Only an empty link is written. A refused write is explained by
    /// re-reading: the row already linked, the call held by another conversation (returned as <c>Holder</c>), or the row
    /// gone. A store failure is <see cref="RowLink.NotLinked"/>, never a link.
    /// </summary>
    private async Task<(RowLink Link, EntityId? Holder)> EnsureRowLinkedAsync(RescueDialEntry entry, CancellationToken ct)
    {
        try
        {
            if (await _conversations.TryLinkRescueRowAsync(entry.Tenant, entry.RescueId, entry.ChannelId, ct).ConfigureAwait(false))
            {
                LogRowLinked(entry.RescueId.Value, entry.ChannelId);
                return (RowLink.Linked, null);
            }

            var row = await _conversations.GetByIdAsync(entry.Tenant, entry.RescueId, ct).ConfigureAwait(false);
            if (row?.VoiceLinkedId is { Length: > 0 } existing)
            {
                if (!string.Equals(existing, entry.ChannelId, StringComparison.Ordinal))
                    LogRowLinkedToAnotherCall(entry.RescueId.Value, existing, entry.ChannelId);
                return (RowLink.Linked, null);
            }

            var holder = await _conversations.FindByVoiceLinkedIdAsync(entry.Tenant, entry.ChannelId, ct).ConfigureAwait(false);
            if (holder is not null)
            {
                return holder.ConversationId == entry.RescueId
                    ? (RowLink.Linked, null)                  // the bridge linked the row after the re-read
                    : (RowLink.HeldElsewhere, holder.ConversationId);
            }

            if (row is null)
                return (RowLink.Gone, null);
            LogRowLinkFailed(entry.RescueId.Value, "the store refused the link and no conversation holds the call");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            LogRowLinkFailed(entry.RescueId.Value, ex.Message);
        }

        return (RowLink.NotLinked, null);
    }

    /// <summary>
    /// One removal pass. Every pass that reaches the store logs whether it removed the row and which pass it was (owner
    /// ruling 2026-12-23, Q1 = A: the hardened re-run tells a late stale read from a row written again after the repeat).
    /// </summary>
    private async Task TryRemoveRowAsync(
        TenantId tenant, EntityId rescueId, ConversationState[] states, bool requireUnlinked, bool settleRepeat)
    {
        try
        {
            var removed = await _conversations.TryRemoveRescueRowAsync(tenant, rescueId, states, requireUnlinked, CancellationToken.None)
                .ConfigureAwait(false);
            LogRowRemoval(rescueId.Value, settleRepeat ? "settle repeat" : "first pass", removed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRowRemovalFailed(rescueId.Value, ex.Message);
        }
    }

    private void OnSettleDue(SettleRepeat repeat)
    {
        lock (_gate)
        {
            if (!_settles.Remove(repeat) || _disposed)
                return;
            repeat.Timer?.Dispose();
            _running.RemoveAll(static t => t.IsCompleted);
            _running.Add(Task.Run(
                () => TryRemoveRowAsync(repeat.Tenant, repeat.RescueId, repeat.States, repeat.RequireUnlinked, settleRepeat: true),
                CancellationToken.None));
        }
    }

    private Task AuditEscalatedAsync(
        TenantId tenant, EntityId originalId, Conversation? original, int attempts, string reason, string? observedOutcome,
        EntityId? keptRow, CancellationToken ct)
    {
        var escalated = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["former_agent"] = FormerAgent(original),
            ["attempts"] = attempts.ToString(CultureInfo.InvariantCulture),
            ["reason"] = reason,
            ["state"] = nameof(ConversationState.WrapUp),
        };
        if (observedOutcome is not null)
            escalated["observed_outcome"] = observedOutcome;
        if (keptRow is { } rescueId)
            escalated["rescue_conversation"] = rescueId.Value;
        return WriteAuditAsync(tenant, originalId, "conversation.callback.escalated", "warning", escalated, ct);
    }

    private async Task WriteAuditAsync(
        TenantId tenant, EntityId originalId, string action, string severity, Dictionary<string, string> metadata, CancellationToken ct)
    {
        try
        {
            await _audit.RecordAsync(
                tenant,
                category: "conversations",
                action: action,
                severity: severity,
                actorId: "system",
                actorType: "system",
                targetId: originalId.Value,
                targetType: "Conversation",
                metadata: metadata,
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogAuditWriteFailed(originalId.Value, action, ex);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var repeat in _settles)
                repeat.Timer?.Dispose();
            _settles.Clear();
        }
    }

    [LoggerMessage(EventId = 9142, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] Conversation {ConversationId} (tenant {TenantId}): rescue call {Attempt} answered and enqueued")]
    private partial void LogEnqueued(string conversationId, string tenantId, int attempt);

    [LoggerMessage(EventId = 9194, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] Conversation {ConversationId} (tenant {TenantId}): rescue cancelled after {Attempts} calls in favour of conversation {OtherConversationId} ({Reason})")]
    private partial void LogCancelled(string conversationId, string tenantId, string otherConversationId, int attempts, string reason);

    [LoggerMessage(EventId = 9190, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Conversation {ConversationId} (tenant {TenantId}): rescue call {Attempt} failed ({OutcomeClass})")]
    private partial void LogFailed(string conversationId, string tenantId, int attempt, string outcomeClass);

    [LoggerMessage(EventId = 9143, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Conversation {ConversationId} (tenant {TenantId}) escalated to the supervisor after {Attempts} calls ({Reason})")]
    private partial void LogEscalated(string conversationId, string tenantId, int attempts, string reason);

    [LoggerMessage(EventId = 9191, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] The rescue conversation {ConversationId} could not be removed: {Reason}")]
    private partial void LogRowRemovalFailed(string conversationId, string reason);

    [LoggerMessage(EventId = 9197, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] The rescue conversation {ConversationId} removal ({Pass}) ran, removed: {Removed}")]
    private partial void LogRowRemoval(string conversationId, string pass, bool removed);

    [LoggerMessage(EventId = 9192, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] The answered rescue conversation {ConversationId} was linked to its call {LinkedId} by the dial outcome")]
    private partial void LogRowLinked(string conversationId, string linkedId);

    [LoggerMessage(EventId = 9193, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] The answered rescue conversation {ConversationId} could not be linked to its call: {Reason}")]
    private partial void LogRowLinkFailed(string conversationId, string reason);

    [LoggerMessage(EventId = 9198, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] The answered rescue conversation {ConversationId} is already linked to {ExistingLinkedId}, not to its call {LinkedId}; the link is kept")]
    private partial void LogRowLinkedToAnotherCall(string conversationId, string existingLinkedId, string linkedId);

    [LoggerMessage(EventId = 9199, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] The answered call of rescue conversation {ConversationId} is tracked by conversation {HolderConversationId}; the unlinked rescue conversation is removed")]
    private partial void LogCallHeldElsewhere(string conversationId, string holderConversationId);

    [LoggerMessage(EventId = 9200, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] The state change of conversation {ConversationId} could not be published; the rescue step stays applied.")]
    private partial void LogPublishFailed(string conversationId, Exception ex);

    [LoggerMessage(EventId = 9141, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] The {Action} audit of conversation {ConversationId} could not be written.")]
    private partial void LogAuditWriteFailed(string conversationId, string action, Exception ex);

    /// <summary>One removal repeat waiting for <see cref="VoiceRescueOptions.RowSettle"/>.</summary>
    private sealed class SettleRepeat(
        CallbackRescueOutcomeApplier owner, TenantId tenant, EntityId rescueId, ConversationState[] states, bool requireUnlinked)
    {
        public TenantId Tenant { get; } = tenant;

        public EntityId RescueId { get; } = rescueId;

        public ConversationState[] States { get; } = states;

        public bool RequireUnlinked { get; } = requireUnlinked;

        public ITimer? Timer { get; set; }

        public void Fire() => owner.OnSettleDue(this);
    }
}
