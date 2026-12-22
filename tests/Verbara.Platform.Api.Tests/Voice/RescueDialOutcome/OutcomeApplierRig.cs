using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Audit;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues.Services;
using Verbara.Platform.Storage.InMemory;

namespace Verbara.Platform.Api.Tests.Voice.RescueDialOutcome;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 2.4: the real <see cref="CallbackRescueOutcomeApplier"/> over one
/// conversation store (InMemory, a detached probe over it, or Postgres), a fake clock, a recording audit and a settable
/// call liveness. It seeds an original with one attempt in flight (the durable record of design D2) and that attempt's
/// rescue row as the originator saves it, and hands the applier outcomes the way the observer does. Two rigs over one
/// database are two pods: each has its own store instance and loads its own entities.
/// </summary>
internal sealed class OutcomeApplierRig : IDisposable
{
    public static readonly TenantId Tenant = new("t-rescue-apply");
    public static readonly DateTimeOffset Start = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    public OutcomeApplierRig(IConversationStore? store = null, DateTimeOffset? start = null)
    {
        Store = store ?? new InMemoryConversationStore();
        Time = new FakeTimeProvider(start ?? Start);
        Applier = new CallbackRescueOutcomeApplier(
            Store, AuthConfig, Audit, EventBus, CallLiveness, Options.Create(Rescue), Time,
            NullLogger<CallbackRescueOutcomeApplier>.Instance);
        _subscription = EventBus.Events.Subscribe(e =>
        {
            if (e is ConversationStateChangedEvent changed)
                lock (_stateChanges)
                    _stateChanges.Add(changed);
        });
    }

    private readonly List<ConversationStateChangedEvent> _stateChanges = [];
    private readonly IDisposable _subscription;

    /// <summary>Every <see cref="ConversationStateChangedEvent"/> the applier published.</summary>
    public IReadOnlyList<ConversationStateChangedEvent> StateChanges
    {
        get
        {
            lock (_stateChanges)
                return [.. _stateChanges];
        }
    }

    public IConversationStore Store { get; }

    public FakeTimeProvider Time { get; }

    public VoiceRescueOptions Rescue { get; } = new();

    public InMemoryTenantAuthConfigStore AuthConfig { get; } = new();

    public IAuditService Audit { get; } = Substitute.For<IAuditService>();

    public PlatformEventBus EventBus { get; } = new();

    public FakeRescueCallLiveness CallLiveness { get; } = new();

    public CallbackRescueOutcomeApplier Applier { get; }

    /// <summary>The agent the seeded original belonged to (the former agent of the audits).</summary>
    public EntityId FormerAgent { get; } = EntityId.New();

    /// <summary>
    /// Seeds a dropped original whose call <paramref name="attempt"/> is in flight (state <paramref name="dialState"/>) and,
    /// unless <paramref name="row"/> is <see langword="false"/>, that call's rescue row in <paramref name="rowState"/>,
    /// linked to <paramref name="rowLinkedId"/> when set and owned by an agent when <paramref name="rowTakenBy"/> is set.
    /// Returns the attempt's routing entry, rebuilt from the record as the sweep rebuilds it.
    /// </summary>
    public async Task<RescueDialEntry> SeedAttemptAsync(
        int attempt = 1,
        string dialState = CallbackRescueDialState.Accepted,
        bool row = true,
        ConversationState rowState = ConversationState.Queued,
        string? rowLinkedId = null,
        EntityId? rowTakenBy = null)
    {
        var now = Time.GetUtcNow();
        var rescueId = EntityId.New();
        var original = new Conversation
        {
            ConversationId = EntityId.New(),
            TenantId = Tenant,
            ContactId = EntityId.New(),
            Channel = ChannelType.Voice,
            State = ConversationState.WrapUp,
            Owner = ConversationOwner.ForAgent(FormerAgent),
            CreatedAt = now - TimeSpan.FromMinutes(3),
            UpdatedAt = now - TimeSpan.FromMinutes(1),
        };
        original.SetMetadata(CallbackRescueKeys.PendingCallbackEval, "true");
        original.SetMetadata("agentLegAbnormal", "true");
        original.SetMetadata("callbackNumber", "+15551230000");
        original.SetMetadata(CallbackRescueKeys.EvalSince, (now - TimeSpan.FromMinutes(1)).ToString("O", CultureInfo.InvariantCulture));
        original.SetMetadata(CallbackRescueKeys.CallbackRescueTaken, "true");
        original.SetMetadata(CallbackRescueKeys.CallbackAttempts, attempt.ToString(CultureInfo.InvariantCulture));
        original.SetMetadata(CallbackRescueKeys.DialRescueId, rescueId.Value);
        original.SetMetadata(CallbackRescueKeys.DialActionId, RescueDialEntry.IdFor(rescueId));
        original.SetMetadata(CallbackRescueKeys.DialAttempt, attempt.ToString(CultureInfo.InvariantCulture));
        original.SetMetadata(CallbackRescueKeys.DialStartedAt, now.ToString("O", CultureInfo.InvariantCulture));
        original.SetMetadata(
            CallbackRescueKeys.DialDeadline,
            RescueDialEntry.DeadlineFor(now, Rescue.OutcomeMargin).ToString("O", CultureInfo.InvariantCulture));
        original.SetMetadata(CallbackRescueKeys.DialState, dialState);
        await Store.SaveAsync(original, CancellationToken.None);

        if (row)
        {
            var rescue = new Conversation
            {
                ConversationId = rescueId,
                TenantId = Tenant,
                ContactId = original.ContactId,
                Channel = ChannelType.Voice,
                State = rowState,
                Owner = rowTakenBy is { } agent ? ConversationOwner.ForAgent(agent) : null,
                CreatedAt = now,
                UpdatedAt = now,
                QueuePriority = -1,
                VoiceLinkedId = rowLinkedId,
            };
            rescue.SetMetadata(CallbackRescueRow.DirectionKey, CallbackRescueRow.Direction);
            rescue.SetMetadata("rescuedFrom", original.ConversationId.Value);
            rescue.SetMetadata(CallbackRescueKeys.CallbackAttempts, attempt.ToString(CultureInfo.InvariantCulture));
            await Store.SaveAsync(rescue, CancellationToken.None);
        }

        return RescueDialEntry.FromRecord(Tenant, original.ConversationId, original.Metadata)
            ?? throw new InvalidOperationException("the seeded record is incomplete");
    }

    /// <summary>The outcome the observer hands over for <paramref name="entry"/>.</summary>
    public Verbara.Platform.Api.Services.RescueDialOutcome Outcome(RescueDialEntry entry, RescueDialOutcomeClass outcomeClass, int? reason = 0, int? cause = null) =>
        new(entry, outcomeClass, outcomeClass == RescueDialOutcomeClass.Answered ? RescueDialClassifier.ReasonAnswered : reason, cause,
            Time.GetUtcNow());

    public Task<Conversation?> OriginalAsync(RescueDialEntry entry) => Store.GetByIdAsync(Tenant, entry.OriginalId, CancellationToken.None);

    public Task<Conversation?> RowAsync(RescueDialEntry entry) => Store.GetByIdAsync(Tenant, entry.RescueId, CancellationToken.None);

    /// <summary>Moves the clock past <see cref="VoiceRescueOptions.RowSettle"/> and waits for the removal repeats due by then.</summary>
    public async Task PassRowSettleAsync()
    {
        Time.Advance(Rescue.RowSettle);
        await Applier.WhenIdleAsync();
    }

    /// <summary>The metadata of every audit record with this action, in the order written.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> AuditsOf(string action) =>
        Audit.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditService.RecordAsync))
            .Select(c => c.GetArguments())
            .Where(a => a[2] is string recorded && recorded == action)
            .Select(a => a[10] as IReadOnlyDictionary<string, string> ?? new Dictionary<string, string>(StringComparer.Ordinal))
            .ToList();

    /// <summary>Every audit action this rig's applier wrote.</summary>
    public IReadOnlyList<string> AuditActions() =>
        Audit.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditService.RecordAsync))
            .Select(c => (string)c.GetArguments()[2]!)
            .ToList();

    /// <summary>The supervisor's re-arm of a stuck original (task 2.6's transition shape: stuck to pending, record cleared).</summary>
    public Task<bool> ReArmAsync(RescueDialEntry entry) =>
        Store.TryApplyRescueStepAsync(Tenant, entry.OriginalId, new RescueStepExpectation
        {
            Ownership = RescueOwnership.Stuck,
            DialActionId = string.Empty,
            DialStates = [string.Empty],
        }, new RescueStepChange
        {
            Set = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CallbackRescueKeys.PendingCallbackEval] = "true",
                [CallbackRescueKeys.EvalSince] = Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            },
            Remove = [CallbackRescueKeys.CallbackStuck, CallbackRescueKeys.NextAttemptAt, .. CallbackRescueKeys.DialRecord],
        }, CancellationToken.None);

    public void Dispose()
    {
        _subscription.Dispose();
        Applier.Dispose();
        EventBus.Dispose();
    }
}
