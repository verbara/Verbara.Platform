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
/// The conversation-end hook of a digital conversation is the existing <see cref="ConversationStateChangedEvent"/>
/// published on the in-process <see cref="PlatformEventBus"/> (there is no dedicated "conversation ended" event): its
/// terminal <see cref="ConversationState.Closed"/> transition is the canonical end signal. A call never solicits on a
/// state transition (csat-reaches-the-customer, design D-voice-moment): its signal is pushed by
/// <see cref="PushVoiceSignalAsync"/> when the caller of a marked call enters <c>Stasis(verbara,csat,…)</c> after a
/// normal agent hangup, so an unmarked call, an abnormal agent death and a never-answered call push none. This service
/// is a <see cref="BackgroundService"/> that subscribes to
/// <c>PlatformEventBus.Events.OfType&lt;ConversationStateChangedEvent&gt;()</c> and, for each <c>Closed</c> transition
/// of a digital conversation, resolves the queue-config snapshot + identity/recipient/locale and pushes a signal —
/// mirroring the <c>VerbaraCapacitySyncService</c> subscription pattern.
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
/// a call's caller leg parked in the survey step is the <c>CustomerChannel</c>, and the contact's
/// <see cref="Contact.PreferredLanguage"/> the locale (default <c>en-US</c>). A fresh
/// <c>SurveyResponseId</c> is minted per signal. A conversation whose queue has no CSAT config (or
/// CSAT disabled) is still pushed with <c>CsatEnabled=false</c> so the orchestrator's
/// queue-disabled skip path owns the decision (single source of truth).
/// </para>
/// </remarks>
internal sealed partial class CsatConversationEndSource : BackgroundService, ICsatConversationEndSource
{
    private const string DefaultLocale = "en-US";

    private const string EmailChannel = "email";

    /// <summary>The conversation metadata key under which the voice bridge persists the caller leg at connect.</summary>
    private const string CustomerChannelMetadataKey = "customerChannel";

    private readonly PlatformEventBus _eventBus;
    private readonly IConversationStore _conversationStore;
    private readonly IQueueStore _queueStore;
    private readonly ISurveyStore _surveyStore;
    private readonly IContactStore _contactStore;
    private readonly CsatEmailReplyTokenSecret _emailReplySecret;
    private readonly ILogger<CsatConversationEndSource> _logger;

    private readonly Subject<CsatConversationEndedSignal> _ended = new();
    private IDisposable? _subscription;

    public CsatConversationEndSource(
        PlatformEventBus eventBus,
        IConversationStore conversationStore,
        IQueueStore queueStore,
        ISurveyStore surveyStore,
        IContactStore contactStore,
        CsatEmailReplyTokenSecret emailReplySecret,
        ILogger<CsatConversationEndSource> logger)
    {
        ArgumentNullException.ThrowIfNull(eventBus);
        ArgumentNullException.ThrowIfNull(conversationStore);
        ArgumentNullException.ThrowIfNull(queueStore);
        ArgumentNullException.ThrowIfNull(surveyStore);
        ArgumentNullException.ThrowIfNull(contactStore);
        ArgumentNullException.ThrowIfNull(emailReplySecret);
        ArgumentNullException.ThrowIfNull(logger);
        _eventBus = eventBus;
        _conversationStore = conversationStore;
        _queueStore = queueStore;
        _surveyStore = surveyStore;
        _contactStore = contactStore;
        _emailReplySecret = emailReplySecret;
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
            .Where(static e => string.Equals(e.NewState, nameof(ConversationState.Closed), StringComparison.Ordinal))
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
    /// Resolves and pushes the ended-conversation signal of a digital conversation on its <c>Closed</c> transition.
    /// Exposed internally so tests can drive the resolution + push without the Rx plumbing. Returns without pushing
    /// (and without throwing) when the conversation is missing, on an unsupported channel, or a call: a call's signal is
    /// pushed only by <see cref="PushVoiceSignalAsync"/>, when the caller of a marked call enters the survey step
    /// (csat-reaches-the-customer, design D-voice-moment; verifier C1 of task 0.10 item 8, owner 2026-12-04). A call's
    /// <c>WrapUp</c> transition pushes nothing: an unmarked call on a CSAT-enabled queue (a rescue duplicate, a call a
    /// <c>queue</c> transfer cleared) has no caller parked to survey.
    /// </summary>
    internal async Task HandleClosedAsync(ConversationStateChangedEvent evt, CancellationToken ct)
    {
        try
        {
            var tenant = new TenantId(evt.TenantId);
            if (!EntityId.IsValid(evt.ConversationId))
                return;

            // Digital channels solicit on the `Closed` transition (design D1). A call never solicits on a state
            // transition: its caller enters the survey step through the dialplan, and the `csat` Stasis handler pushes
            // its signal (PushVoiceSignalAsync). Checked before the store read, which a call's WrapUp then never pays.
            if (!string.Equals(evt.NewState, nameof(ConversationState.Closed), StringComparison.Ordinal))
                return;

            var conversation = await _conversationStore
                .GetByIdAsync(tenant, EntityId.From(evt.ConversationId), ct).ConfigureAwait(false);
            if (conversation is null || conversation.Channel is ChannelType.Voice)
                return;

            // conversations-close-after-inactivity (D6): a system close (inactivity, inactivity-backlog,
            // customer-returned) is silent toward the customer ("sin aviso") and is not a served interaction, so it
            // never solicits CSAT, whatever the owner or the queue's CSAT configuration.
            if (conversation.Metadata.TryGetValue(ConversationCloseReasons.MetadataKey, out var closedReason)
                && IsSystemCloseReason(closedReason))
            {
                return;
            }

            if (await BuildSignalAsync(tenant, conversation, customerChannel: null, ct).ConfigureAwait(false) is { } signal)
                _ended.OnNext(signal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogResolutionError(ex, evt.ConversationId);
        }
    }

    /// <summary>
    /// Pushes the voice signal of a marked call whose caller entered <c>Stasis(verbara,csat,…)</c> after a normal agent
    /// hangup (csat-reaches-the-customer, design D-voice-moment; spec "Voice survey entry after the agent leaves").
    /// <paramref name="customerChannel"/> is the caller leg parked in the survey step; when it is empty the caller leg
    /// the bridge persisted at connect is used. A tenant with no active CSAT survey still gets the signal, with
    /// <c>SurveyId</c> empty, so Pro releases the caller with <c>no-survey</c> (spec "End signal carries the caller
    /// channel (Pro)", fixture <c>voiceNoSurvey</c>). Returns whether a signal was pushed; never throws but on
    /// cancellation.
    /// </summary>
    internal async Task<bool> PushVoiceSignalAsync(Conversation conversation, string? customerChannel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        try
        {
            if (conversation.Channel is not ChannelType.Voice)
                return false;

            if (string.IsNullOrEmpty(customerChannel)
                && conversation.Metadata.TryGetValue(CustomerChannelMetadataKey, out var callerLeg)
                && !string.IsNullOrEmpty(callerLeg))
            {
                customerChannel = callerLeg;
            }

            var signal = await BuildSignalAsync(conversation.TenantId, conversation, customerChannel, ct).ConfigureAwait(false);
            if (signal is null)
                return false;

            _ended.OnNext(signal);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogResolutionError(ex, conversation.ConversationId.Value);
            return false;
        }
    }

    /// <summary>
    /// The signal of <paramref name="conversation"/>: the queue-config snapshot, the tenant's active CSAT survey, the
    /// contact's locale and its address on the effective channel. Null when the channel is not one the engine routes
    /// over, or when a digital conversation's tenant has no active CSAT survey (nothing to solicit against, as before);
    /// a call with no active survey gets <c>SurveyId</c> empty (audit round 1, Pro F4).
    /// </summary>
    private async Task<CsatConversationEndedSignal?> BuildSignalAsync(
        TenantId tenant, Conversation conversation, string? customerChannel, CancellationToken ct)
    {
        var nativeChannel = MapChannel(conversation.Channel);
        if (nativeChannel is null)
            return null; // unsupported channel (whatsapp/etc.) — the engine handles voice + email/sms/webchat

        var isVoice = conversation.Channel is ChannelType.Voice;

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

        // Active CSAT survey for the tenant → SurveyId; QuestionId is the well-known constant. A digital conversation
        // with none is not solicited; a call is still pushed with SurveyId empty, so Pro releases its parked caller
        // with `no-survey` (design D-voice-driver; the early return stays for digital channels only).
        var surveys = await _surveyStore.GetActiveAsync(tenant, ct).ConfigureAwait(false);
        var csatSurvey = surveys.FirstOrDefault(s => s.Type == SurveyType.Csat);
        if (csatSurvey is null && !isVoice)
            return null;

        var locale = DefaultLocale;
        var contact = await _contactStore
            .GetByIdAsync(tenant, conversation.ContactId, ct).ConfigureAwait(false);
        if (contact is not null && !string.IsNullOrWhiteSpace(contact.PreferredLanguage))
            locale = contact.PreferredLanguage!;

        // The effective channel and its recipient (design D-recipient): the queue's preferred channel when the
        // conversation can be surveyed there, else its own channel. On a fallback the signal carries no override.
        var (effectiveChannel, recipientAddress) = ResolveRecipient(conversation.Channel, preferredChannel, contact);

        // No usable email reply secret (spec csat "CSAT email reply token secret", design D-gate): email is not offered.
        // ResolveRecipient already lets a preferred email fall back; a conversation whose effective channel is still
        // email, on a queue with CSAT on, gets no signal at all (no email, no Pro counter). A queue with CSAT off keeps
        // its signal, so Pro's queue-disabled skip still counts it. The secret is read here, at first use.
        if (csatEnabled
            && string.Equals(effectiveChannel, EmailChannel, StringComparison.Ordinal)
            && !_emailReplySecret.IsUsable)
        {
            return null;
        }

        if (preferredChannel is not null && effectiveChannel != preferredChannel)
        {
            LogPreferredChannelFallback(conversation.ConversationId.Value, preferredChannel, nativeChannel);
            preferredChannel = null;
        }

        return new CsatConversationEndedSignal
        {
            TenantId = tenant.Value,
            ConversationId = conversation.ConversationId.Value,
            QueueName = queueName,
            NativeChannel = nativeChannel,
            Locale = locale,
            SurveyId = csatSurvey?.SurveyId.Value ?? string.Empty,
            QuestionId = SurveyQuestionIds.CsatRating,
            SurveyResponseId = EntityId.New().Value,
            CsatEnabled = csatEnabled,
            PreferredChannel = preferredChannel,
            SamplingRatePercent = samplingRatePercent,
            RecipientAddress = recipientAddress,
            // Only a call has a caller leg (the one parked in the survey step).
            CustomerChannel = isVoice && !string.IsNullOrEmpty(customerChannel) ? customerChannel : null,
        };
    }

    /// <summary>
    /// The effective channel and the contact's address on it (design D-recipient). <c>email</c> and <c>sms</c>
    /// qualify when the contact has an address on that channel, and <c>email</c> only while the email reply secret is
    /// usable (design D-gate); <c>voice</c> and <c>webchat</c> only as the conversation's own channel (the caller parked
    /// in Stasis, the visitor's session). Anything else falls back to the conversation's own channel. The address is
    /// the email or SMS address, the voice address for a call (informational), and null for webchat (the socket path).
    /// No contact counts as no address.
    /// </summary>
    private (string Channel, string? Address) ResolveRecipient(
        ChannelType native, string? preferred, Contact? contact)
    {
        var nativeName = MapChannel(native)!;
        if (preferred is not null)
        {
            ChannelType? preferredType = preferred switch
            {
                "email" => ChannelType.Email,
                "sms" => ChannelType.Sms,
                _ => null,
            };
            if (preferredType is { } addressed && contact?.FindAddress(addressed)?.Address is { } preferredAddress
                && (addressed is not ChannelType.Email || _emailReplySecret.IsUsable))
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
