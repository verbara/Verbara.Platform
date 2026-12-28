using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Verbara.Platform.Api.Health;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;
using Verbara.Sdk.Pro.Cluster.Leadership;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// W5b — leader-gated background sweep that ORIGINATES a rescue callback to a customer whose
/// answered voice call dropped because the AGENT'S leg died mid-call (power/network loss). On
/// such a hangup the voice bridge (task A1) parks the conversation in <see cref="ConversationState.WrapUp"/>
/// and stamps <c>Metadata["pendingCallbackEval"] == "true"</c> plus the call context
/// (<c>agentLegAbnormal</c>, <c>callbackEvalSince</c>, <c>callbackNumber</c>, <c>originQueueId</c>).
/// This worker drains that set after the per-tenant grace and, for each call that is WORTHY of
/// rescue, dials the customer back into their ORIGINAL queue at the FRONT via
/// <see cref="ICallbackOriginator.SendRescueDialAsync"/> (which pre-creates the new tracked
/// rescue conversation). The dial's outcome, not the action response, decides the attempt.
///
/// <para><b>Grace + cancel-on-return:</b> the per-tenant
/// <see cref="TenantAuthConfig.VoiceCallbackGraceSeconds"/> (default 25) bounds how long after the
/// drop we wait before calling back. <c>&lt;= 0</c> disables voice rescue for the tenant: a drop the rescue
/// has not taken is simply unmarked, one it has taken is escalated with <c>rescue_disabled</c>. The grace also
/// gives a transient blip time to self-heal: only after it elapses does the worthiness check run.</para>
///
/// <para><b>Worthiness:</b> a callback fires only when the agent leg ended ABNORMALLY
/// (<c>agentLegAbnormal == "true"</c>) OR — as a backstop for a "clean" hangup whose cause was
/// mis-classified — the owning agent is confirmed GONE (W3 liveness <see cref="IAgentLivenessStore"/>
/// reports not-alive, or the agent is <see cref="AgentState.Offline"/>). A clean end with the agent
/// still present is treated as a normal wrap-up (false positive) and the marker is cleared with no
/// callback.</para>
///
/// <para><b>One durable attempt per call (rescue-callback-follows-the-dial-outcome, design D2, D5, D8, D10, D11;
/// Platform/ADR-0054):</b> every write to the original is a conditional <see cref="IConversationStore.TryApplyRescueStepAsync"/>
/// transition, and only its winner acts. Per original and sweep, in order: an attempt in flight is never called again
/// (its entry is re-registered from the durable record, and at its deadline the attempt is decided by the outcome this pod
/// observed and could not write yet, else by
/// <see cref="CallbackRescueOutcomeApplier.ApplyDeadlineAsync(RescueDialEntry, RescueDialOutcome?, Func{RescueDecidedOutcome?}, CancellationToken)"/>); the grace; the take step (the first sweep after the
/// grace that finds the drop worthy sets <c>callbackRescueTaken</c>, records the drop instant and starts a rescue row's count
/// at 0, rescue-callback-follow-ups design D1, D5; an unworthy drop is cleared and never taken); the
/// tenant cap (1 + <c>voice_callback_max_retries</c>, never more than <see cref="CallbackRescueOutcomeApplier.MaxCallbackAttempts"/>);
/// the due time (<c>callbackNextAttemptAt</c>, else the end of the grace); cancel-on-return (a
/// conversation the contact started after the drop, or a newer drop of theirs, resolves the original with
/// <c>callbackCancelled</c>; a newer wrap-up still in its grace defers the call; skipped with no usable number, whose
/// contact many callers share; design D7 and rescue-callback-follow-ups design D1-D3);
/// the <c>voice_unavailable</c> window (the due
/// time + <see cref="VoiceRescueOptions.RescueWindow"/> passed with nothing sent); the connection pre-check (nothing is
/// persisted while the primary AMI connection is down); the resolve step (a not-dialable rescue escalates with no attempt
/// persisted); the persist step (the attempt counted, its record <c>sending</c>, before anything is sent); the send step
/// and its D2 state (accepted, uncertain, unsent = refunded, refused = escalated <c>originate_failed</c>). The outcome
/// itself is applied by the <see cref="CallbackRescueOutcomeApplier"/>, the observer's sink.</para>
///
/// <para><b>Leader-gated (ADR-0022 Phase A.5 pattern):</b> the sweep runs on every voice-capable pod
/// but only the elected leader for <see cref="CallbackRescueLeaderResources.Sweep"/> acts — a single
/// pod originates cluster-wide, honouring the AMI single-writer contract. Unlike the W3/W4/W5 digital
/// sweeps, voice is cluster-only (the whole voice/AMI stack registers solely inside the
/// cluster-connection branch), so this worker + its lease only exist on a clustered voice-AMI pod and
/// are always Postgres-lease-gated — there is no single-node path and no <c>AlwaysLeader</c> stub.</para>
///
/// <para><b>Idempotent + restart-tolerant:</b> each candidate is re-loaded before acting, and every write is a
/// conditional transition, so a raced state change, a late outcome or a pod that lost the lease changes nothing; the
/// durable attempt record, not the in-memory routing entry, is the truth after a restart.</para>
/// </summary>
internal sealed partial class CallbackRescueWorker : BackgroundService
{
    /// <summary>Default sweep cadence — every 5 s.</summary>
    public static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(5);

    /// <summary>The grace of a tenant with no auth-config row (the column default).</summary>
    private const int DefaultGraceSeconds = 25;

    private static readonly IReadOnlyList<string> s_dueKeys = [CallbackRescueKeys.NextAttemptAt];

    private static readonly IReadOnlyList<string> s_clearKeys = [CallbackRescueKeys.PendingCallbackEval, CallbackRescueKeys.NextAttemptAt];

    private readonly IConversationStore _conversations;
    private readonly ICallbackOriginator _originator;
    private readonly IRescueDialRegistry _registry;
    private readonly CallbackRescueOutcomeApplier _applier;
    private readonly ITenantAuthConfigStore _authConfigStore;
    private readonly IAgentLivenessStore _liveness;
    private readonly IAgentStore _agents;
    private readonly IVoiceConnectionStatus _voice;
    private readonly IClusterLeader _leader;
    private readonly ILogger<CallbackRescueWorker> _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _sweepInterval;
    private readonly TimeSpan _outcomeMargin;
    private readonly TimeSpan _rescueWindow;

    public CallbackRescueWorker(
        IConversationStore conversations,
        ICallbackOriginator originator,
        IRescueDialRegistry registry,
        CallbackRescueOutcomeApplier applier,
        ITenantAuthConfigStore authConfigStore,
        IAgentLivenessStore liveness,
        IAgentStore agents,
        IVoiceConnectionStatus voice,
        IOptions<VoiceRescueOptions> options,
        [FromKeyedServices(CallbackRescueLeaderResources.Sweep)] IClusterLeader leader,
        ILogger<CallbackRescueWorker> logger,
        TimeProvider? clock = null,
        TimeSpan? sweepInterval = null)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        ArgumentNullException.ThrowIfNull(originator);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(applier);
        ArgumentNullException.ThrowIfNull(authConfigStore);
        ArgumentNullException.ThrowIfNull(liveness);
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(leader);
        ArgumentNullException.ThrowIfNull(logger);

        _conversations = conversations;
        _originator = originator;
        _registry = registry;
        _applier = applier;
        _authConfigStore = authConfigStore;
        _liveness = liveness;
        _agents = agents;
        _voice = voice;
        _leader = leader;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _sweepInterval = sweepInterval ?? DefaultSweepInterval;
        _outcomeMargin = options.Value.OutcomeMargin;
        _rescueWindow = options.Value.RescueWindow;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_sweepInterval, _clock);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogSweepFailed(ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown — host is stopping. Don't rethrow.
        }
        catch (Exception fatalEx)
        {
            LogWorkerCrash(nameof(CallbackRescueWorker), fatalEx.Message, fatalEx);
            throw;
        }
    }

    /// <summary>
    /// Single sweep pass. Public so tests can drive the loop deterministically without
    /// depending on <see cref="PeriodicTimer"/> ticks. Leader-gated: followers no-op on
    /// the first line.
    /// </summary>
    public async Task SweepOnceAsync(CancellationToken ct)
    {
        if (!_leader.IsLeader)
            return;                                   // leader-gated; followers no-op

        var policies = new Dictionary<string, TenantRescuePolicy>(StringComparer.Ordinal);   // per sweep

        foreach (var conv in await _conversations.ListPendingCallbackEvalAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await EvaluateAsync(conv.TenantId, conv.ConversationId, policies, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // One original's failure (a store blip) must not stop the sweep for every other pending rescue.
                LogEvaluateFailed(conv.ConversationId.Value, ex);
            }
        }

        foreach (var failure in _registry.ListUnappliedFailures())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await CleanUpUnappliedFailureAsync(failure, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogEvaluateFailed(failure.OriginalId.Value, ex);
            }
        }
    }

    /// <summary>
    /// An observed failure this pod holds because no write of it returned (rescue-callback-follow-ups, audit round 7): once a
    /// person closed or resolved its original, the pending list no longer names it, so its rescue row is removed here. An
    /// original still in WrapUp is left to its deadline, or, escalated, to the supervisor.
    /// </summary>
    private async Task CleanUpUnappliedFailureAsync(RescueDialEntry failure, CancellationToken ct)
    {
        var original = await _conversations.GetByIdAsync(failure.Tenant, failure.OriginalId, ct).ConfigureAwait(false);
        if (original is { State: ConversationState.WrapUp })
            return;
        await _applier.RemoveFailedRowAsync(failure).ConfigureAwait(false);
        _registry.Forget(failure.ActionId);
    }

    private async Task EvaluateAsync(
        TenantId tenantId, EntityId conversationId, Dictionary<string, TenantRescuePolicy> policies, CancellationToken ct)
    {
        // Re-load + re-check: a raced state change or another pod must not double-act (and every write below is
        // conditional on what was read here, design D11).
        var conv = await _conversations.GetByIdAsync(tenantId, conversationId, ct).ConfigureAwait(false);
        if (conv is null || conv.State != ConversationState.WrapUp)
            return;
        if (!IsTrue(conv, CallbackRescueKeys.PendingCallbackEval) || conv.Metadata.ContainsKey(CallbackRescueKeys.CallbackStuck))
            return;

        // An attempt in flight is decided by its outcome or its deadline, never by a second call (design D2). A `sending`
        // record (a restart between persist and response) is treated as uncertain: counted, waiting for the deadline.
        if (Read(conv, CallbackRescueKeys.DialState) is { Length: > 0 })
        {
            await SettleAttemptInFlightAsync(conv, ct).ConfigureAwait(false);
            return;
        }

        var now = _clock.GetUtcNow();
        var policy = await PolicyForAsync(tenantId, policies, ct).ConfigureAwait(false);
        if (policy.GraceSeconds <= 0)
        {
            // The tenant switched voice rescue off (rescue-callback-follow-ups design D8): a customer the rescue owes a call,
            // a re-armed original included, goes to the supervisor; a drop it has not taken is only unmarked.
            if (IsTrue(conv, CallbackRescueKeys.CallbackRescueTaken))
            {
                var counted = ReadAttempts(conv);
                await _applier.EscalateAsync(
                    tenantId, conversationId, RescueStepExpectation.PendingWithNoAttemptInFlight(counted), counted, "rescue_disabled", ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await ClearPendingAsync(conv, ct, notTaken: true).ConfigureAwait(false);
            }

            return;
        }

        // Grace window (also gives cancel-on-return / transient-blip time).
        if (!TryReadInstant(conv, CallbackRescueKeys.EvalSince, out var evalSince))
        {
            // Missing/corrupt timestamp (the bridge always writes "O") — we can't bound the grace, so
            // clear the marker to self-bound the pending set rather than re-listing it every sweep.
            await ClearPendingAsync(conv, ct).ConfigureAwait(false);
            return;
        }

        var graceEnd = evalSince + TimeSpan.FromSeconds(policy.GraceSeconds);
        if (now < graceEnd)
            return;                                   // not ready yet

        // The take step (design D10): once, on the first sweep after the grace that finds the drop worthy. An unworthy
        // drop (an ordinary wrap-up) is cleared and never taken; a refund, a schedule and the re-arm keep the mark. The clear
        // expects an untaken row: another replica may have found the agent gone and taken the drop since this one read it.
        var takenNow = !IsTrue(conv, CallbackRescueKeys.CallbackRescueTaken);
        if (takenNow)
        {
            if (!await IsWorthyAsync(conv, ct).ConfigureAwait(false))
            {
                await ClearPendingAsync(conv, ct, notTaken: true).ConfigureAwait(false);   // clean end + agent present → no callback
                return;
            }

            if (!await TakeAsync(conv, ct).ConfigureAwait(false))
                return;                               // another processor changed the original first
        }

        // What a won take left differs from what was loaded: a rescue row counts from 0 and no earlier due time stands.
        var attempts = takenNow && CallbackRescueRow.IsRescueRow(conv) ? 0 : ReadAttempts(conv);
        var noAttemptInFlight = RescueStepExpectation.PendingWithNoAttemptInFlight(attempts);
        if (attempts >= policy.Cap)
        {
            // The outcome that reached the cap escalates in its own transition; this covers an original whose count
            // already reached the tenant's cap (an earlier image, or a cap lowered by SQL).
            await _applier.EscalateAsync(tenantId, conversationId, noAttemptInFlight, attempts, "max_attempts", ct)
                .ConfigureAwait(false);
            return;
        }

        // The due time of the next call (design D5): the retry delay after a failure, else the end of the grace.
        var due = !takenNow && TryReadInstant(conv, CallbackRescueKeys.NextAttemptAt, out var nextAttemptAt) ? nextAttemptAt : graceEnd;
        if (now < due)
            return;

        // Cancel-on-return (design D7; rescue-callback-follow-ups design D1-D3): before every call, the first one included,
        // a customer back in a conversation started after the drop, or whose newer drop has its own rescue, gets no call
        // from this one. Without a usable number no call will be placed and the contact may be shared by every
        // withheld-number caller, so another conversation of it says nothing about this customer.
        var number = UsableCallbackNumberOf(conv);
        if (number is not null)
        {
            var droppedAt = TryReadInstant(conv, CallbackRescueKeys.DroppedAt, out var dropInstant) ? dropInstant : evalSince;
            var other = await _conversations.FindOpenOutsideRescueChainAsync(tenantId, conv.ContactId, conversationId, droppedAt, ct)
                .ConfigureAwait(false);
            if (other is { Kind: RescueReturnKind.Pending })
            {
                // Not decided yet: the next sweeps ask again. The due time restarts here, so the wait never counts toward
                // the voice_unavailable window. A lost write means another processor changed the original first.
                await _conversations.TryApplyRescueStepAsync(tenantId, conversationId, noAttemptInFlight, new RescueStepChange
                {
                    Set = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [CallbackRescueKeys.NextAttemptAt] = now.ToString("O", CultureInfo.InvariantCulture),
                    },
                }, ct).ConfigureAwait(false);
                return;
            }

            if (other is not null)
            {
                await _applier.CancelAsync(
                    tenantId, conversationId, noAttemptInFlight, attempts, other.ConversationId,
                    other.Kind == RescueReturnKind.Superseded
                        ? CallbackRescueOutcomeApplier.SupersededReason
                        : CallbackRescueOutcomeApplier.ReturnedReason,
                    ct).ConfigureAwait(false);
                return;
            }
        }

        // Local failures are bounded per due call (design D8): a call that has not reached the send within the window
        // since it fell due goes to the supervisor; a refund does not move the due time.
        if (now >= due + _rescueWindow)
        {
            await _applier.EscalateAsync(tenantId, conversationId, noAttemptInFlight, attempts, "voice_unavailable", ct)
                .ConfigureAwait(false);
            return;
        }

        // The connection pre-check (design D8): nothing is persisted while the primary AMI connection is down.
        if (!_voice.Read().IsConnected)
        {
            LogVoiceUnavailable(conversationId.Value, tenantId.Value);
            return;
        }

        // The resolve step (design D1, D2): every "cannot be dialed" answer is known before an attempt is persisted.
        var originQueueId = Read(conv, "originQueueId");
        var resolution = number is null || string.IsNullOrWhiteSpace(originQueueId)
            ? RescueDialResolution.Refused(RescueDialNotDialable.NoNumberOrQueue)
            : await _originator.ResolveRescueDialAsync(tenantId, conversationId, number, EntityId.From(originQueueId), ct)
                .ConfigureAwait(false);
        if (resolution.Plan is not { } plan)
        {
            await _applier.EscalateAsync(tenantId, conversationId, noAttemptInFlight, attempts, resolution.EscalationReason!, ct)
                .ConfigureAwait(false);
            return;
        }

        // The persist step (design D2): the attempt is counted and its record committed before anything is sent, so an
        // outcome that beats the action response finds it, and a crash after this line never calls a second time.
        var attempt = attempts + 1;
        var rescueId = EntityId.New();
        var dialId = RescueDialEntry.IdFor(rescueId);
        var startedAt = _clock.GetUtcNow();
        var deadline = RescueDialEntry.DeadlineFor(startedAt, _outcomeMargin);
        var persisted = await _conversations.TryApplyRescueStepAsync(tenantId, conversationId, noAttemptInFlight, new RescueStepChange
        {
            Set = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CallbackRescueKeys.CallbackAttempts] = Text(attempt),
                [CallbackRescueKeys.DialRescueId] = rescueId.Value,
                [CallbackRescueKeys.DialActionId] = dialId,
                [CallbackRescueKeys.DialAttempt] = Text(attempt),
                [CallbackRescueKeys.DialStartedAt] = startedAt.ToString("O", CultureInfo.InvariantCulture),
                [CallbackRescueKeys.DialDeadline] = deadline.ToString("O", CultureInfo.InvariantCulture),
                [CallbackRescueKeys.DialState] = CallbackRescueDialState.Sending,
            },
        }, ct).ConfigureAwait(false);
        if (!persisted)
            return;                                   // a lease hand-off or a late outcome: the other processor's write stands

        // The send step (design D1, D8).
        RescueDialSendResult sent;
        try
        {
            sent = await _originator.SendRescueDialAsync(plan, rescueId, attempt, startedAt, deadline, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The originator never throws for a send failure; anything else (the rescue row's save) leaves the call
            // possibly placed as far as this worker knows: uncertain, counted, decided by its outcome or deadline.
            LogSendThrew(conversationId.Value, rescueId.Value, ex);
            sent = new RescueDialSendResult(RescueDialSendState.Uncertain, Error: ex.Message);
        }

        await ApplySendResultAsync(conv, dialId, attempt, attempts, sent, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The send states of design D2, each a transition from <c>sending</c> under this attempt's action id: an outcome
    /// that was applied first (it may beat the action response) has cleared the record, so the send step loses.
    /// </summary>
    private async Task ApplySendResultAsync(
        Conversation conv, string dialId, int attempt, int attemptsBefore, RescueDialSendResult sent, CancellationToken ct)
    {
        var justPersisted = new RescueStepExpectation
        {
            Ownership = RescueOwnership.Pending,
            DialActionId = dialId,
            DialStates = CallbackRescueDialState.JustPersisted,
        };

        switch (sent.State)
        {
            case RescueDialSendState.Accepted:
                await SetDialStateAsync(conv, justPersisted, CallbackRescueDialState.Accepted, ct).ConfigureAwait(false);
                break;

            case RescueDialSendState.Uncertain:
                await SetDialStateAsync(conv, justPersisted, CallbackRescueDialState.Uncertain, ct).ConfigureAwait(false);
                break;

            case RescueDialSendState.Unsent:
                // Definitely never sent (design D8): the attempt is given back; the due time does not move.
                var refunded = await _conversations.TryApplyRescueStepAsync(conv.TenantId, conv.ConversationId, justPersisted, new RescueStepChange
                {
                    Set = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [CallbackRescueKeys.CallbackAttempts] = Text(attemptsBefore),
                    },
                    Remove = CallbackRescueKeys.DialRecord,
                }, ct).ConfigureAwait(false);
                if (refunded)
                    LogRefunded(conv.ConversationId.Value, conv.TenantId.Value, attempt, sent.SkipReason);
                break;

            case RescueDialSendState.Refused:
                // Asterisk refused the action: no call, the attempt stays counted, and a refusal is not one of the three
                // retried causes (design D3): the supervisor gets it at once.
                await _applier.EscalateAsync(conv.TenantId, conv.ConversationId, justPersisted, attempt, "originate_failed", ct)
                    .ConfigureAwait(false);
                break;
        }
    }

    private async Task SetDialStateAsync(Conversation conv, RescueStepExpectation expected, string state, CancellationToken ct)
    {
        await _conversations.TryApplyRescueStepAsync(conv.TenantId, conv.ConversationId, expected, new RescueStepChange
        {
            Set = new Dictionary<string, string>(StringComparer.Ordinal) { [CallbackRescueKeys.DialState] = state },
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// An attempt in flight (design D2): before its deadline, make sure this pod routes its events (a restart or a lease
    /// move left no entry); at its deadline, apply the outcome this pod observed and could not write yet, else decide it from
    /// the rescue row (rescue-callback-follow-ups, design D4). The stale bound of that outcome is read before its
    /// application starts (again after Asterisk is asked), and not while it runs. The entry is forgotten only once the attempt is settled.
    /// </summary>
    private async Task SettleAttemptInFlightAsync(Conversation conv, CancellationToken ct)
    {
        var entry = RescueDialEntry.FromRecord(conv.TenantId, conv.ConversationId, conv.Metadata);
        if (entry is null)
        {
            // An incomplete record cannot be routed nor given a deadline: its call may exist, so it is counted and the
            // supervisor gets it now, as at a deadline with no outcome.
            LogIncompleteRecord(conv.ConversationId.Value, conv.TenantId.Value);
            await _applier.EscalateAsync(conv.TenantId, conv.ConversationId, new RescueStepExpectation
            {
                Ownership = RescueOwnership.Pending,
                DialActionId = Read(conv, CallbackRescueKeys.DialActionId) ?? string.Empty,
                DialStates = CallbackRescueDialState.InFlight,
            }, ReadAttempts(conv), CallbackRescueOutcomeApplier.NoOutcomeClass, ct).ConfigureAwait(false);
            return;
        }

        var now = _clock.GetUtcNow();
        if (now < entry.Deadline)
        {
            if (_registry.RegisterFromRecord(conv.TenantId, conv.ConversationId, conv.Metadata))
                LogEntryRebuilt(conv.ConversationId.Value, entry.ActionId);
            return;
        }

        var decided = _registry.TryGetDecided(entry.ActionId, now);
        if (decided is { Expired: false })
        {
            if (await _applier.ApplyOutcomeAsync(decided.Outcome, ct).ConfigureAwait(false) != RescueOutcomeStep.NotReturned)
                _registry.Forget(entry.ActionId);
            return;
        }

        // Not decided yet (nobody answered the leg, or it is up and its row could not be linked): the entry stays, and the
        // next sweep asks again. The outcome can be decided while Asterisk is asked, so it is read again before a leg that is
        // gone counts as no outcome.
        var step = await _applier.ApplyDeadlineAsync(
            entry, decided?.Outcome, () => _registry.TryGetDecided(entry.ActionId, _clock.GetUtcNow()), ct).ConfigureAwait(false);
        if (step != RescueOutcomeStep.NotReturned)
            _registry.Forget(entry.ActionId);
    }

    private async Task<bool> IsWorthyAsync(Conversation conv, CancellationToken ct)
    {
        // Worthiness: abnormal agent-leg cause OR the owning agent is confirmed gone (liveness backstop).
        if (IsTrue(conv, CallbackRescueKeys.AgentLegAbnormal))
            return true;
        if (conv.Owner is not { Kind: ConversationOwnerKind.Agent, OwnerId: { } agentId })
            return false;
        if (!await _liveness.IsAliveAsync(conv.TenantId, agentId, ct).ConfigureAwait(false))
            return true;
        var agent = await _agents.GetByIdAsync(conv.TenantId, agentId, ct).ConfigureAwait(false);
        return agent?.State == AgentState.Offline;
    }

    /// <summary>
    /// The take step (design D10; rescue-callback-follow-ups design D1, D5): the original becomes rescue-owned, its drop
    /// instant is kept apart from <c>callbackEvalSince</c>, which a re-arm re-stamps, and no earlier due time stands. A rescue
    /// row carries the attempt number of the drop it was dialed for, so its own drop counts from 0; on any other row a stored
    /// count is of calls an earlier image already placed for this same drop, so it stays.
    /// </summary>
    private Task<bool> TakeAsync(Conversation conv, CancellationToken ct)
    {
        var set = new Dictionary<string, string>(StringComparer.Ordinal) { [CallbackRescueKeys.CallbackRescueTaken] = "true" };
        if (CallbackRescueRow.IsRescueRow(conv))
            set[CallbackRescueKeys.CallbackAttempts] = "0";
        if (string.IsNullOrWhiteSpace(Read(conv, CallbackRescueKeys.DroppedAt)))
            set[CallbackRescueKeys.DroppedAt] = Read(conv, CallbackRescueKeys.EvalSince)!;   // parsed by the grace check above

        return _conversations.TryApplyRescueStepAsync(conv.TenantId, conv.ConversationId, new RescueStepExpectation
        {
            Ownership = RescueOwnership.Pending,
            NotTaken = true,
            DialActionId = string.Empty,
            DialStates = [string.Empty],
        }, new RescueStepChange { Set = set, Remove = s_dueKeys }, ct);
    }

    /// <summary>Clears the marker of an original the rescue does not act on (disabled tenant, unworthy drop, corrupt grace).</summary>
    /// <remarks>With <paramref name="notTaken"/>, an original another processor took since it was read keeps its mark.</remarks>
    private Task<bool> ClearPendingAsync(Conversation conv, CancellationToken ct, bool notTaken = false) =>
        _conversations.TryApplyRescueStepAsync(
            conv.TenantId, conv.ConversationId, RescueStepExpectation.PendingWithNoAttemptInFlight() with { NotTaken = notTaken },
            new RescueStepChange { Remove = s_clearKeys }, ct);

    private async Task<TenantRescuePolicy> PolicyForAsync(
        TenantId tenantId, Dictionary<string, TenantRescuePolicy> policies, CancellationToken ct)
    {
        if (policies.TryGetValue(tenantId.Value, out var policy))
            return policy;
        var cfg = await _authConfigStore.GetAsync(tenantId.Value, ct).ConfigureAwait(false);
        policy = new TenantRescuePolicy(
            GraceSecondsOf(cfg),
            CallbackRescueOutcomeApplier.CapFor(cfg?.VoiceCallbackMaxRetries ?? CallbackRescueOutcomeApplier.DefaultMaxRetries));
        policies[tenantId.Value] = policy;
        return policy;
    }

    /// <summary>A tenant's rescue grace in seconds, the column default without a config row; 0 or less = the rescue is off.</summary>
    internal static int GraceSecondsOf(TenantAuthConfig? config) => config?.VoiceCallbackGraceSeconds ?? DefaultGraceSeconds;

    /// <summary>
    /// The number a rescue of <paramref name="conv"/> may call, or <see langword="null"/> when none is known to be the
    /// customer's or it is the address of a shared contact. Read by the cancel check and by the resolve step, so both decide
    /// on the same number (rescue-callback-follow-ups, design D3).
    /// </summary>
    private static string? UsableCallbackNumberOf(Conversation conv)
    {
        var number = StampedNumberOf(conv);
        return !string.IsNullOrWhiteSpace(number) && !SharedContactAddresses.IsShared(new ChannelAddress(ChannelType.Voice, number))
            ? number
            : null;
    }

    /// <summary>
    /// The number the row gives for the customer (design D12). On the two rows of a rescue call <c>callbackNumber</c> is not
    /// it, whatever it holds: an earlier image stamped it from the caller id the leg announced. A rescue row is called back on
    /// the number its own call dialed (none, when an earlier image saved the row); another conversation that holds a rescue
    /// call's linked id has none.
    /// </summary>
    private static string? StampedNumberOf(Conversation conv)
    {
        if (CallbackRescueRow.IsRescueRow(conv))
            return Read(conv, CallbackRescueKeys.RescueDialedNumber);
        return RescueDialEntry.RescueIdOf(conv.VoiceLinkedId) is null ? Read(conv, "callbackNumber") : null;
    }

    private static string? Read(Conversation conv, string key) =>
        conv.Metadata.TryGetValue(key, out var value) ? value : null;

    private static bool IsTrue(Conversation conv, string key) => Read(conv, key) == "true";

    private static int ReadAttempts(Conversation conv) =>
        int.TryParse(Read(conv, CallbackRescueKeys.CallbackAttempts), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>Reads an instant the rescue keeps on an original; false when the key is absent or holds no instant.</summary>
    internal static bool TryReadInstant(Conversation conv, string key, out DateTimeOffset value)
    {
        value = default;
        if (!DateTimeOffset.TryParse(Read(conv, key), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return false;
        value = parsed.ToUtcInstant();
        return true;
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A tenant's rescue settings, read once per sweep: the grace in seconds and the call cap.</summary>
    private readonly record struct TenantRescuePolicy(int GraceSeconds, int Cap);

    [LoggerMessage(EventId = 9140, Level = LogLevel.Error,
        Message = "Callback-rescue sweep failed.")]
    partial void LogSweepFailed(Exception ex);

    [LoggerMessage(EventId = 9146, Level = LogLevel.Error,
        Message = "Callback-rescue could not evaluate conversation {ConversationId}; the next sweep tries again.")]
    partial void LogEvaluateFailed(string conversationId, Exception ex);

    [LoggerMessage(EventId = 9147, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] Conversation {ConversationId} (tenant {TenantId}): the voice connection is down; no rescue call is counted (design D8).")]
    partial void LogVoiceUnavailable(string conversationId, string tenantId);

    [LoggerMessage(EventId = 9148, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] Conversation {ConversationId} (tenant {TenantId}): rescue call {Attempt} never sent ({SkipReason}); the attempt is given back.")]
    partial void LogRefunded(string conversationId, string tenantId, int attempt, Verbara.Sdk.Pro.Dialer.Execution.OriginateSkipReason? skipReason);

    [LoggerMessage(EventId = 9144, Level = LogLevel.Critical,
        Message = "[WORKER] {WorkerName} crashed fatally — host will shut down for restart. Reason: {Reason}")]
    partial void LogWorkerCrash(string workerName, string reason, Exception ex);

    [LoggerMessage(EventId = 9149, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Conversation {ConversationId}: the send of rescue {RescueId} threw; the attempt is counted and waits for its outcome or deadline.")]
    partial void LogSendThrew(string conversationId, string rescueId, Exception ex);

    [LoggerMessage(EventId = 9195, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] Conversation {ConversationId} (tenant {TenantId}) carries an incomplete rescue attempt record; escalated.")]
    partial void LogIncompleteRecord(string conversationId, string tenantId);

    [LoggerMessage(EventId = 9196, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] Conversation {ConversationId}: the routing entry of {ActionId} was rebuilt from its durable record.")]
    partial void LogEntryRebuilt(string conversationId, string actionId);
}
