using System.Reactive.Linq;
using System.Reactive.Subjects;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Pro.CsatRunner.Contracts;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Platform's in-process implementation of the Pro-defined
/// <see cref="ICsatConversationEndSource"/> trigger seam (csat-runner Phase E2, task 5b.4;
/// Platform/ADR-0020 + verbara-meta/ADR-0005 open-core boundary). Pro defines the trigger; Platform
/// owns the conversation lifecycle and the per-queue CSAT configuration and pushes a
/// <see cref="CsatConversationEndedSignal"/> onto the hot <see cref="Ended"/> stream each time a
/// conversation (webchat/email/sms, and — since csat-completion — voice) on a CSAT-configured queue
/// ends. Pro's <c>CsatRunnerOrchestrator</c> subscribes to <see cref="Ended"/> for the process lifetime and
/// applies the license, queue-enabled, sampling, and preferred-channel gates on each signal — it
/// never calls back into Platform.
/// </summary>
/// <remarks>
/// <para>
/// The conversation-end hook is the existing <see cref="ConversationStateChangedEvent"/> published on
/// the in-process <see cref="PlatformEventBus"/> (there is no dedicated "conversation ended" event).
/// For digital channels the terminal <see cref="ConversationState.Closed"/> transition is the canonical
/// end signal; voice conversations never reach <see cref="ConversationState.Closed"/> — they solicit on
/// the answered <see cref="ConversationState.WrapUp"/> transition, and NEVER on the never-answered
/// <see cref="ConversationState.Abandoned"/> (design D1). This service is a
/// <see cref="BackgroundService"/> that subscribes to
/// <c>PlatformEventBus.Events.OfType&lt;ConversationStateChangedEvent&gt;()</c> and, for each matching
/// terminal transition, resolves the queue-config snapshot + identity/recipient/locale and pushes a
/// signal — mirroring the <c>VerbaraCapacitySyncService</c> subscription pattern.
/// </para>
/// <para>
/// Resolution: the <see cref="Conversation"/> (channel + CSAT queue + contact) is loaded via
/// <see cref="IConversationStore"/>, its queue named by <see cref="CsatQueueResolver"/>; only the supported channels
/// (<see cref="ChannelType.WebChat"/>/<see cref="ChannelType.Email"/>/<see cref="ChannelType.Sms"/>/<see cref="ChannelType.Voice"/>)
/// proceed. The queue's <see cref="CsatConfig"/> snapshot
/// (<c>Enabled</c>/<c>PreferredChannel</c>/<c>SamplingRatePercent</c>) comes from
/// <see cref="IQueueStore"/>; the tenant's active CSAT <see cref="Survey"/> yields the
/// <c>SurveyId</c> (<c>QuestionId</c> = <see cref="SurveyQuestionIds.CsatRating"/>); the
/// <see cref="Contact"/>'s address on the effective channel is the recipient (design D-recipient; null for webchat),
/// a call's persisted caller leg is the <c>CustomerChannel</c>, and the contact's
/// <see cref="Contact.PreferredLanguage"/> the locale (default <c>en-US</c>). A fresh
/// <c>SurveyResponseId</c> is minted per signal. A conversation whose queue has no CSAT config (or
/// CSAT disabled) is still pushed with <c>CsatEnabled=false</c> so the orchestrator's
/// queue-disabled skip path owns the decision (single source of truth).
/// </para>
/// </remarks>
internal sealed partial class CsatConversationEndSource : BackgroundService, ICsatConversationEndSource
{
    private const string DefaultLocale = "en-US";

    /// <summary>The conversation metadata key under which the voice bridge persists the caller leg at connect.</summary>
    private const string CustomerChannelMetadataKey = "customerChannel";

    private readonly PlatformEventBus _eventBus;
    private readonly IConversationStore _conversationStore;
    private readonly IQueueStore _queueStore;
    private readonly ISurveyStore _surveyStore;
    private readonly IContactStore _contactStore;
    private readonly ILogger<CsatConversationEndSource> _logger;

    private readonly Subject<CsatConversationEndedSignal> _ended = new();
    private IDisposable? _subscription;

    public CsatConversationEndSource(
        PlatformEventBus eventBus,
        IConversationStore conversationStore,
        IQueueStore queueStore,
        ISurveyStore surveyStore,
        IContactStore contactStore,
        ILogger<CsatConversationEndSource> logger)
    {
        ArgumentNullException.ThrowIfNull(eventBus);
        ArgumentNullException.ThrowIfNull(conversationStore);
        ArgumentNullException.ThrowIfNull(queueStore);
        ArgumentNullException.ThrowIfNull(surveyStore);
        ArgumentNullException.ThrowIfNull(contactStore);
        ArgumentNullException.ThrowIfNull(logger);
        _eventBus = eventBus;
        _conversationStore = conversationStore;
        _queueStore = queueStore;
        _surveyStore = surveyStore;
        _contactStore = contactStore;
        _logger = logger;
    }

    /// <inheritdoc />
    public IObservable<CsatConversationEndedSignal> Ended => _ended;

    /// <summary>Exposed for testing — true once the end-event subscription is attached.</summary>
    internal bool IsSubscribed => Volatile.Read(ref _subscription) is not null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _subscription = _eventBus.Events
            .OfType<ConversationStateChangedEvent>()
            .Where(static e => IsSolicitTerminalState(e.NewState))
            .Subscribe(
                onNext: evt => HandleClosedSafely(evt, stoppingToken),
                onError: HandleSubscriptionFault,
                onCompleted: () => { /* normal completion — host shutting down */ });

        stoppingToken.Register(() => _subscription?.Dispose());

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }

    private static bool IsSystemCloseReason(string reason) =>
        reason is ConversationCloseReasons.Inactivity
            or ConversationCloseReasons.InactivityBacklog
            or ConversationCloseReasons.CustomerReturned;

    private void HandleClosedSafely(ConversationStateChangedEvent evt, CancellationToken ct)
    {
        // Fire-and-forget: the Rx subscription is synchronous, but signal resolution is async.
        // Failures are swallowed (logged) so one bad conversation never faults the whole stream.
        _ = HandleClosedAsync(evt, ct);
    }

    private void HandleSubscriptionFault(Exception ex)
    {
        LogSubscriptionFault(ex.Message);
        Interlocked.Exchange(ref _subscription, null);
    }

    /// <summary>
    /// Resolves and pushes the ended-conversation signal. Exposed internally so tests can drive the
    /// resolution + push without the Rx plumbing. Returns without pushing (and without throwing) when
    /// the conversation is missing or on a non-digital channel.
    /// </summary>
    internal async Task HandleClosedAsync(ConversationStateChangedEvent evt, CancellationToken ct)
    {
        try
        {
            var tenant = new TenantId(evt.TenantId);
            if (!EntityId.IsValid(evt.ConversationId))
                return;

            var conversation = await _conversationStore
                .GetByIdAsync(tenant, EntityId.From(evt.ConversationId), ct).ConfigureAwait(false);
            if (conversation is null)
                return;

            var nativeChannel = MapChannel(conversation.Channel);
            if (nativeChannel is null)
                return; // unsupported channel (whatsapp/etc.) — the engine handles voice + email/sms/webchat

            // Terminal-state / channel reconciliation (design D1): digital channels solicit on the
            // `Closed` transition; voice conversations never reach `Closed` — they solicit on the
            // answered `WrapUp` transition (never on the never-answered `Abandoned`). A transition that
            // does not match the conversation's channel (e.g. a digital `WrapUp`, or a voice `Closed`)
            // is not a CSAT solicit event, so it is ignored.
            var isVoice = conversation.Channel is ChannelType.Voice;
            var isVoiceWrapUp = isVoice && string.Equals(evt.NewState, nameof(ConversationState.WrapUp), StringComparison.Ordinal);
            var isDigitalClosed = !isVoice && string.Equals(evt.NewState, nameof(ConversationState.Closed), StringComparison.Ordinal);
            if (!isVoiceWrapUp && !isDigitalClosed)
                return;

            // conversations-close-after-inactivity (D6): a system close (inactivity, inactivity-backlog,
            // customer-returned) is silent toward the customer ("sin aviso") and is not a served interaction, so it
            // never solicits CSAT, whatever the owner or the queue's CSAT configuration.
            if (conversation.Metadata.TryGetValue(ConversationCloseReasons.MetadataKey, out var closedReason)
                && IsSystemCloseReason(closedReason))
            {
                return;
            }

            // Queue-config snapshot (Enabled / PreferredChannel / SamplingRatePercent).
            string queueName = string.Empty;
            var csatEnabled = false;
            string? preferredChannel = null;
            int? samplingRatePercent = null;
            // The queue comes from the one CSAT queue rule (design D-queue-link): the queue Owner, else the last queue
            // that owned the conversation, else a voice call's first-connection stamp. An agent who accepted the
            // conversation from a queue owns it now; its queue is still the CSAT queue (#754).
            var queue = await CsatQueueResolver.ResolveAsync(_queueStore, tenant, conversation, ct).ConfigureAwait(false);
            if (queue is not null)
            {
                queueName = queue.Name;
                if (queue.Csat is { } csat)
                {
                    csatEnabled = csat.Enabled;
                    preferredChannel = csat.PreferredChannel;
                    samplingRatePercent = csat.SamplingRatePercent;
                }
            }

            // Active CSAT survey for the tenant → SurveyId; QuestionId is the well-known constant.
            var surveys = await _surveyStore.GetActiveAsync(tenant, ct).ConfigureAwait(false);
            var csatSurvey = surveys.FirstOrDefault(s => s.Type == SurveyType.Csat);
            if (csatSurvey is null)
                return; // no CSAT survey configured for the tenant — nothing to solicit against

            var locale = DefaultLocale;
            var contact = await _contactStore
                .GetByIdAsync(tenant, conversation.ContactId, ct).ConfigureAwait(false);
            if (contact is not null && !string.IsNullOrWhiteSpace(contact.PreferredLanguage))
                locale = contact.PreferredLanguage!;

            // The effective channel and its recipient (design D-recipient): the queue's preferred channel when the
            // conversation can be surveyed there, else its own channel. On a fallback the signal carries no override.
            var (effectiveChannel, recipientAddress) = ResolveRecipient(conversation.Channel, preferredChannel, contact);
            if (preferredChannel is not null && effectiveChannel != preferredChannel)
            {
                LogPreferredChannelFallback(evt.ConversationId, preferredChannel, nativeChannel);
                preferredChannel = null;
            }

            // The caller leg the bridge persisted at connect; only a call has one.
            string? customerChannel = null;
            if (isVoice
                && conversation.Metadata.TryGetValue(CustomerChannelMetadataKey, out var callerLeg)
                && !string.IsNullOrEmpty(callerLeg))
            {
                customerChannel = callerLeg;
            }

            var signal = new CsatConversationEndedSignal
            {
                TenantId = evt.TenantId,
                ConversationId = evt.ConversationId,
                QueueName = queueName,
                NativeChannel = nativeChannel,
                Locale = locale,
                SurveyId = csatSurvey.SurveyId.Value,
                QuestionId = SurveyQuestionIds.CsatRating,
                SurveyResponseId = EntityId.New().Value,
                CsatEnabled = csatEnabled,
                PreferredChannel = preferredChannel,
                SamplingRatePercent = samplingRatePercent,
                RecipientAddress = recipientAddress,
                CustomerChannel = customerChannel,
            };

            _ended.OnNext(signal);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogResolutionError(ex, evt.ConversationId);
        }
    }

    /// <summary>
    /// The effective channel and the contact's address on it (design D-recipient). <c>email</c> and <c>sms</c>
    /// qualify when the contact has an address on that channel; <c>voice</c> and <c>webchat</c> only as the
    /// conversation's own channel (the caller parked in Stasis, the visitor's session). Anything else falls back to the
    /// conversation's own channel. The address is the email or SMS address, the voice address for a call
    /// (informational), and null for webchat (the socket path). No contact counts as no address.
    /// </summary>
    private static (string Channel, string? Address) ResolveRecipient(
        ChannelType native, string? preferred, Contact? contact)
    {
        var nativeName = MapChannel(native)!;
        if (preferred is not null)
        {
            var preferredType = preferred switch
            {
                "email" => ChannelType.Email,
                "sms" => ChannelType.Sms,
                _ => (ChannelType?)null,
            };
            if (preferredType is { } addressed && contact?.FindAddress(addressed)?.Address is { } preferredAddress)
                return (preferred, preferredAddress);
            if (string.Equals(preferred, nativeName, StringComparison.Ordinal) && native is ChannelType.Voice or ChannelType.WebChat)
                return (preferred, AddressOn(native, contact));
        }

        return (nativeName, AddressOn(native, contact));
    }

    private static string? AddressOn(ChannelType channel, Contact? contact) =>
        channel is ChannelType.WebChat ? null : contact?.FindAddress(channel)?.Address;

    // Channels the CSAT engine routes over; every other ChannelType is out of scope. Voice joins the
    // digital channels (csat-completion, Platform/ADR-0020): its adapter is Pro-owned but Platform still
    // resolves and pushes the end signal for it, keyed on the voice-specific terminal state (see D1).
    private static string? MapChannel(ChannelType channel) => channel switch
    {
        ChannelType.WebChat => "webchat",
        ChannelType.Email => "email",
        ChannelType.Sms => "sms",
        ChannelType.Voice => "voice",
        _ => null,
    };

    // The terminal transitions that MAY solicit CSAT: `Closed` for the digital channels and `WrapUp`
    // (answered) for voice. `Abandoned` (never-answered voice) is deliberately excluded — there is no
    // served interaction to rate. The handler reconciles the state against the conversation's channel.
    private static bool IsSolicitTerminalState(string newState) =>
        string.Equals(newState, nameof(ConversationState.Closed), StringComparison.Ordinal) ||
        string.Equals(newState, nameof(ConversationState.WrapUp), StringComparison.Ordinal);

    public override void Dispose()
    {
        _subscription?.Dispose();
        _ended.Dispose();
        base.Dispose();
    }

    [LoggerMessage(1, LogLevel.Critical,
        "[CSAT] Conversation-end trigger subscription faulted — orchestrator will stop receiving signals. Reason: {Reason}")]
    private partial void LogSubscriptionFault(string reason);

    [LoggerMessage(2, LogLevel.Error,
        "[CSAT] Failed to resolve conversation-end signal for conversation {ConversationId}")]
    private partial void LogResolutionError(Exception ex, string conversationId);

    [LoggerMessage(3, LogLevel.Information,
        "[CSAT] Conversation {ConversationId} cannot be surveyed on its queue's preferred channel {PreferredChannel}; it falls back to its own channel {NativeChannel}")]
    private partial void LogPreferredChannelFallback(string conversationId, string preferredChannel, string nativeChannel);
}
