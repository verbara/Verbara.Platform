using System.Globalization;
using Microsoft.Extensions.Options;
using Verbara.Platform.Core;
using Verbara.Sdk;
using Verbara.Sdk.Live.Server;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Reads the outcome of every rescue dial from the primary AMI connection (rescue-callback-follows-the-dial-outcome,
/// design D1, D3; Platform/ADR-0054 §1, §3). Each dial is registered as a <see cref="RescueDialEntry"/> after its attempt
/// is persisted and before its Originate is sent (<see cref="DialAsync{TResult}"/>), so an outcome that arrives before
/// the action response still finds it. Two events are routed to an entry, matched on <see cref="ManagerEvent.RawFields"/>:
/// <list type="bullet">
///   <item><c>OriginateResponse</c> by <c>ActionID</c> = the entry's action id (its <c>Uniqueid</c> is never a key; it
///   is the channel id with one pre-assigned, <c>&lt;unknown&gt;</c> without, phase 0 (e));</item>
///   <item><c>Hangup</c> by <c>Uniqueid</c> = the entry's pre-assigned channel id: the dialed leg's Q.850 cause.</item>
/// </list>
/// Unknown ids and every other event are ignored. A <c>Hangup</c> that arrives first stores its cause and decides
/// nothing alone (an answered leg's hangup is the bridge's); a <c>Reason 0</c>/<c>1</c>/<c>3</c> failure decides from a stored
/// cause, or waits up to <see cref="VoiceRescueOptions.HangupCauseWait"/> for one; any other response decides at once.
/// The decided outcome (<see cref="RescueDialClassifier"/>) is handed to the <see cref="IRescueDialOutcomeSink"/> off the
/// AMI event loop; a duplicate or a later event of that dial is ignored.
/// <para>
/// A decided entry is kept, with its outcome, until the sink reports that the transition on the original returned
/// (rescue-callback-follow-ups, design D4). Until then it is delivered again after each of
/// <see cref="VoiceRescueOptions.OutcomeApplyRetryDelays"/>, and from its deadline on each sweep applies it too,
/// even if re-deliveries are left (<see cref="TryGetDecided"/>). Past the deadline by more than <see cref="StaleAfterDeadline"/> no delivery of it starts; one
/// already running may finish, and wins only while the attempt is still in flight.
/// </para>
/// <para>
/// It subscribes to the primary connection's <c>OnEvent</c> on first use only (the defer-external-seams rule, as
/// <c>SupervisorListenObserver</c>): a host with no AMI boots, and nothing here runs at host start. The in-memory entry
/// only routes events; the durable attempt record is the truth, and the sweep re-registers an entry from it
/// (<see cref="RegisterFromRecord"/>) after a restart or a lease move. An entry whose deadline passed more than
/// <see cref="StaleAfterDeadline"/> ago is dropped (the deadline sweep has settled it). The event handler never throws.
/// </para>
/// </summary>
internal sealed partial class RescueDialOutcomeObserver : IRescueDialRegistry, IDisposable
{
    private const string PrimaryNode = "primary";
    private const string UnknownUniqueId = "<unknown>";

    /// <summary>How long past its deadline an entry is kept, and an application of a decided one may still start (the stale bound).</summary>
    internal static readonly TimeSpan StaleAfterDeadline = TimeSpan.FromMinutes(1);

    private readonly VerbaraServerPool _pool;
    private readonly IRescueDialOutcomeSink _sink;
    private readonly TimeProvider _time;
    private readonly TimeSpan _hangupCauseWait;
    private readonly IReadOnlyList<TimeSpan> _applyRetryDelays;
    private readonly ILogger<RescueDialOutcomeObserver> _logger;
    private readonly Func<ManagerEvent, ValueTask> _handler;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PendingDial> _byActionId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingDial> _byChannelId = new(StringComparer.Ordinal);
    private readonly List<Task> _deliveries = [];
    private readonly CancellationTokenSource _stopping = new();
    private IAmiConnection? _observed;
    private bool _disposed;

    public RescueDialOutcomeObserver(
        VerbaraServerPool pool,
        IRescueDialOutcomeSink sink,
        IOptions<VoiceRescueOptions> options,
        TimeProvider time,
        ILogger<RescueDialOutcomeObserver> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _pool = pool;
        _sink = sink;
        _time = time;
        _hangupCauseWait = options.Value.HangupCauseWait;
        _applyRetryDelays = options.Value.OutcomeApplyRetryDelays;
        _logger = logger;
        _handler = OnEventAsync;
    }

    /// <summary>
    /// Subscribes to the primary connection's <c>OnEvent</c> when it is not yet observed (first use, or a new connection
    /// object). Does nothing when no primary server exists or after disposal.
    /// </summary>
    public void EnsureObserving()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            var connection = _pool.GetServer(PrimaryNode)?.Connection;
            if (connection is null || ReferenceEquals(connection, _observed))
                return;

            if (_observed is not null)
                _observed.OnEvent -= _handler;
            connection.OnEvent += _handler;
            _observed = connection;
        }
    }

    /// <summary>
    /// Registers <paramref name="entry"/> and then sends its dial: the routing entry exists before anything can produce an
    /// event for it (design D1, D2). The caller has already persisted the attempt. What <paramref name="send"/> returns
    /// is returned as is; the entry stays registered whatever it returns (a caller that knows no call exists calls
    /// <see cref="Forget"/>).
    /// </summary>
    public async Task<TResult> DialAsync<TResult>(
        RescueDialEntry entry, Func<CancellationToken, Task<TResult>> send, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(send);
        Register(entry);
        return await send(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Registers a routing entry (subscribing on first use). Idempotent: an entry already registered for the action id
    /// is kept with whatever it has already read. Returns whether a new entry was registered.
    /// </summary>
    public bool Register(RescueDialEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.ActionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.ChannelId);
        EnsureObserving();
        lock (_gate)
        {
            if (_disposed)
                return false;
            PruneStale(_time.GetUtcNow());
            if (_byActionId.ContainsKey(entry.ActionId))
                return false;
            var pending = new PendingDial(entry);
            _byActionId[entry.ActionId] = pending;
            _byChannelId[entry.ChannelId] = pending;
            return true;
        }
    }

    /// <summary>
    /// Registers the entry of the attempt in flight recorded on an original (design D2), when this pod has none for it.
    /// Returns whether a new entry was registered; an absent or incomplete record registers nothing.
    /// </summary>
    public bool RegisterFromRecord(TenantId tenant, EntityId originalId, IReadOnlyDictionary<string, string> metadata) =>
        RescueDialEntry.FromRecord(tenant, originalId, metadata) is { } entry && Register(entry);

    /// <summary>
    /// Whether an entry is registered for the action id: still undecided, or decided with no transition of its outcome
    /// returned yet.
    /// </summary>
    public bool IsTracking(string actionId)
    {
        lock (_gate)
            return _byActionId.ContainsKey(actionId);
    }

    /// <inheritdoc />
    public RescueDecidedOutcome? TryGetDecided(string actionId, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _byActionId.TryGetValue(actionId, out var pending) && pending.Outcome is { } outcome
                ? new RescueDecidedOutcome(outcome, IsPastStaleBound(pending, now))
                : null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<RescueDialEntry> ListUnappliedFailures()
    {
        lock (_gate)
        {
            return [.. _byActionId.Values
                .Where(static pending => pending.Outcome is { Class: not RescueDialOutcomeClass.Answered })
                .Select(static pending => pending.Entry)];
        }
    }

    /// <summary>
    /// Drops the entry of the action id, if any, with its cause wait and its next re-delivery (the dial was never sent, or
    /// was settled elsewhere).
    /// </summary>
    public void Forget(string actionId)
    {
        lock (_gate)
        {
            if (_byActionId.TryGetValue(actionId, out var pending))
                Remove(pending);
        }
    }

    /// <summary>
    /// Completes when every outcome handed to the sink so far has been applied: the causal signal a test awaits after it
    /// delivers events (the sink runs off the AMI event loop).
    /// </summary>
    internal async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_gate)
                running = [.. _deliveries.Where(static t => !t.IsCompleted)];
            if (running.Length == 0)
                return;
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    private ValueTask OnEventAsync(ManagerEvent evt)
    {
        try
        {
            Handle(evt);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEventFailed(ex.Message);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Routes one AMI event; the testable core of the <c>OnEvent</c> handler.</summary>
    internal void Handle(ManagerEvent evt)
    {
        var fields = evt.RawFields;
        if (fields is null || Field(fields, "Event") is not { } name)
            return;

        PendingDial? decided = null;
        if (string.Equals(name, "OriginateResponse", StringComparison.OrdinalIgnoreCase))
        {
            if (Field(fields, "ActionID") is not { } actionId)
                return;
            lock (_gate)
            {
                if (_disposed || !_byActionId.TryGetValue(actionId, out var pending) || pending.ResponseAt is not null)
                    return;                                    // unknown id, or a duplicate response (decided or not)

                pending.ResponseAt = _time.GetUtcNow();
                pending.Success = string.Equals(Field(fields, "Response"), "Success", StringComparison.OrdinalIgnoreCase);
                pending.Reason = ParseInt(Field(fields, "Reason"));
                var uniqueId = Field(fields, "Uniqueid");
                if (uniqueId is not null && uniqueId != UnknownUniqueId
                    && !string.Equals(uniqueId, pending.Entry.ChannelId, StringComparison.Ordinal))
                {
                    LogUniqueIdMismatch(actionId, uniqueId);    // a cross-check only; the ActionID routes
                }

                if (RescueDialClassifier.WaitsForCause(pending.Success, pending.Reason) && pending.Cause is null)
                    pending.CauseWait = _time.CreateTimer(
                        static state => ((WaitState)state!).Observer.OnCauseWaitElapsed(((WaitState)state).Dial),
                        new WaitState(this, pending), _hangupCauseWait, Timeout.InfiniteTimeSpan);
                else
                    decided = Decide(pending);
            }
        }
        else if (string.Equals(name, "Hangup", StringComparison.OrdinalIgnoreCase))
        {
            if (Field(fields, "Uniqueid") is not { } channelId)
                return;
            lock (_gate)
            {
                if (_disposed || !_byChannelId.TryGetValue(channelId, out var pending) || pending.Cause is not null)
                    return;                                    // not a rescue leg, or a duplicate hangup
                if (ParseInt(Field(fields, "Cause")) is not { } cause)
                    return;

                pending.Cause = cause;
                if (pending.CauseWait is not null)
                    decided = Decide(pending);                 // the response was waiting for this cause
            }
        }

        if (decided is not null)
            DeliverDecided(decided);
    }

    private void OnCauseWaitElapsed(PendingDial pending)
    {
        PendingDial decided;
        lock (_gate)
        {
            if (_disposed || pending.CauseWait is null)         // decided or dropped since
                return;
            decided = Decide(pending);
        }

        DeliverDecided(decided);
    }

    /// <summary>
    /// Classes the dial and keeps its outcome on the entry. Caller holds <see cref="_gate"/>; the response has been read.
    /// </summary>
    private static PendingDial Decide(PendingDial pending)
    {
        var observedAt = pending.ResponseAt!.Value;
        var outcomeClass = RescueDialClassifier.Classify(
            pending.Success, pending.Reason, pending.Cause, observedAt - pending.Entry.StartedAt);
        pending.CauseWait?.Dispose();
        pending.CauseWait = null;
        // An answered call's cause is the end of the conversation, not of the dial.
        var cause = outcomeClass == RescueDialOutcomeClass.Answered ? null : pending.Cause;
        pending.Outcome = new RescueDialOutcome(pending.Entry, outcomeClass, pending.Reason, cause, observedAt);
        return pending;
    }

    /// <summary>Caller holds <see cref="_gate"/>.</summary>
    private void Remove(PendingDial pending)
    {
        pending.Removed = true;
        pending.CauseWait?.Dispose();
        pending.CauseWait = null;
        pending.Redelivery?.Dispose();
        pending.Redelivery = null;
        if (_byActionId.TryGetValue(pending.Entry.ActionId, out var registered) && ReferenceEquals(registered, pending))
            _byActionId.Remove(pending.Entry.ActionId);
        if (_byChannelId.TryGetValue(pending.Entry.ChannelId, out var current) && ReferenceEquals(current, pending))
            _byChannelId.Remove(pending.Entry.ChannelId);
    }

    /// <summary>Caller holds <see cref="_gate"/>.</summary>
    private void PruneStale(DateTimeOffset now)
    {
        var stale = _byActionId.Values.Where(pending => IsPastStaleBound(pending, now)).ToList();
        foreach (var pending in stale)
            Remove(pending);
    }

    private static bool IsPastStaleBound(PendingDial pending, DateTimeOffset now) => IsPastStaleBound(pending.Entry, now);

    /// <summary>Whether the attempt's deadline passed by more than <see cref="StaleAfterDeadline"/>.</summary>
    internal static bool IsPastStaleBound(RescueDialEntry entry, DateTimeOffset now) => now - entry.Deadline > StaleAfterDeadline;

    /// <summary>The first delivery of an outcome just decided.</summary>
    private void DeliverDecided(PendingDial decided)
    {
        var outcome = decided.Outcome!;
        LogOutcome(outcome.Entry.RescueId.Value, outcome.Entry.Attempt, outcome.ClassName, outcome.Reason, outcome.Cause);
        Deliver(decided);
    }

    /// <summary>
    /// Hands the outcome to the sink off the AMI event loop; tracked for <see cref="WhenIdleAsync"/>. Does nothing once the
    /// entry was dropped (its attempt is settled) or its stale bound passed. A delivery checks the bound here only, on
    /// purpose (rescue-callback-follow-ups, design D4): one that started before it may write after it.
    /// </summary>
    private void Deliver(PendingDial pending)
    {
        lock (_gate)
        {
            if (_disposed || pending.Removed || IsPastStaleBound(pending, _time.GetUtcNow()))
                return;
            var ct = _stopping.Token;
            _deliveries.RemoveAll(static t => t.IsCompleted);
            _deliveries.Add(Task.Run(() => DeliverSafelyAsync(pending, ct), CancellationToken.None));
        }
    }

    /// <summary>
    /// One delivery (design D4): the entry is dropped only when the transition on the original returned; otherwise the next
    /// re-delivery is scheduled, and after the last one the entry waits for the deadline sweep.
    /// </summary>
    private async Task DeliverSafelyAsync(PendingDial pending, CancellationToken ct)
    {
        string failure;
        try
        {
            if (await _sink.OnOutcomeAsync(pending.Outcome!, ct).ConfigureAwait(false))
            {
                lock (_gate)
                    Remove(pending);
                return;
            }

            failure = "its call could not be linked to the rescue conversation";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failure = ex.Message;
        }

        int left;
        lock (_gate)
        {
            if (_disposed || pending.Removed)
                return;
            left = _applyRetryDelays.Count - pending.Redeliveries;
            if (left > 0)
            {
                pending.Redelivery?.Dispose();
                pending.Redelivery = _time.CreateTimer(
                    static state => ((WaitState)state!).Observer.Deliver(((WaitState)state).Dial),
                    new WaitState(this, pending), _applyRetryDelays[pending.Redeliveries], Timeout.InfiniteTimeSpan);
                pending.Redeliveries++;
            }
        }

        LogDeliveryFailed(pending.Entry.RescueId.Value, left, failure);
    }

    private static int? ParseInt(string? text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>A raw AMI field, by exact name first, then ignoring case (Asterisk spells some ids <c>Uniqueid</c>).</summary>
    private static string? Field(IReadOnlyDictionary<string, string> fields, string name)
    {
        if (fields.TryGetValue(name, out var exact))
            return string.IsNullOrEmpty(exact) ? null : exact;
        foreach (var (key, value) in fields)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrEmpty(value) ? null : value;
        }

        return null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_observed is not null)
                _observed.OnEvent -= _handler;
            _observed = null;
            foreach (var pending in _byActionId.Values.ToList())
                Remove(pending);
        }

        _stopping.Cancel();
        _stopping.Dispose();
    }

    [LoggerMessage(EventId = 9180, Level = LogLevel.Information,
        Message = "[VOICE-RESCUE] Rescue {RescueId} call {Attempt}: dial outcome {OutcomeClass} (reason {Reason}, cause {Cause})")]
    private partial void LogOutcome(string rescueId, int attempt, string outcomeClass, int? reason, int? cause);

    [LoggerMessage(EventId = 9181, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] OriginateResponse {ActionId} carries Uniqueid {UniqueId}, not its channel id; routed by ActionID")]
    private partial void LogUniqueIdMismatch(string actionId, string uniqueId);

    [LoggerMessage(EventId = 9182, Level = LogLevel.Warning,
        Message = "[VOICE-RESCUE] An AMI event could not be routed to a rescue dial: {Reason}")]
    private partial void LogEventFailed(string reason);

    [LoggerMessage(EventId = 9183, Level = LogLevel.Error,
        Message = "[VOICE-RESCUE] The dial outcome of rescue {RescueId} could not be applied ({RedeliveriesLeft} re-deliveries left before its deadline decides): {Reason}")]
    private partial void LogDeliveryFailed(string rescueId, int redeliveriesLeft, string reason);

    /// <summary>One registered dial and what has been read for it. Guarded by the observer's gate.</summary>
    private sealed class PendingDial(RescueDialEntry entry)
    {
        public RescueDialEntry Entry { get; } = entry;

        public DateTimeOffset? ResponseAt { get; set; }

        public bool Success { get; set; }

        public int? Reason { get; set; }

        public int? Cause { get; set; }

        /// <summary>Set while a <c>Reason 0</c>/<c>1</c> response waits for the leg's cause.</summary>
        public ITimer? CauseWait { get; set; }

        /// <summary>The classified outcome, once decided; kept until a transition of it returned (design D4).</summary>
        public RescueDialOutcome? Outcome { get; set; }

        /// <summary>The re-deliveries scheduled so far.</summary>
        public int Redeliveries { get; set; }

        /// <summary>The next re-delivery, while one is due.</summary>
        public ITimer? Redelivery { get; set; }

        /// <summary>The entry left the registry: nothing more is delivered for it.</summary>
        public bool Removed { get; set; }
    }

    private sealed record WaitState(RescueDialOutcomeObserver Observer, PendingDial Dial);
}
