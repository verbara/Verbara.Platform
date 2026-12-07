using System.Text.Json;
using Microsoft.Extensions.Logging;
using Verbara.Platform.Channels.WebChat;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Pro.CsatRunner.Contracts;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Platform's in-process implementation of the Pro-defined <see cref="ICsatConversationSignal"/> seam (Platform/ADR-0020,
/// verbara-meta/ADR-0005 open-core boundary). Pro's webchat channel adapter calls <see cref="SendSystemMessageAsync"/>
/// through DI, once the webchat conversation is Closed and its license, queue and sampling gates passed, with the frozen
/// call of <c>csat-conversation-signal.v1.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// Platform sends no conversation message (csat-reaches-the-customer, design D-webchat; spec csat "Platform records the
/// webchat solicitation"). For <c>csat_requested</c> it resolves the conversation's CSAT queue
/// (<see cref="CsatQueueResolver"/>) and the tenant's active CSAT survey itself, mints the <c>responseToken</c> bound to
/// the conversation (<c>cid</c>) and the survey (<c>svi</c>), and records the solicitation with the conversation's
/// session address (<see cref="WebChatConversationMetadata.SessionAddressOf"/>) in
/// <see cref="ICsatWebChatSolicitationStore"/>, where the visitor's <c>csat_context_request</c> finds it from any
/// replica. Then it sends the token-free hint to a session of that address on this replica, best effort.
/// </para>
/// <para>
/// Nothing is recorded for another <c>systemMessageType</c>, for a conversation that is not webchat or records no usable
/// session address, or while <c>Csat:WebChatTokenSecret</c> is unset or shorter than 32 bytes (spec csat "Webchat CSAT
/// token secret"): the visitor's request then answers <c>"context": null</c>. A conversation, CSAT queue or active CSAT
/// survey that cannot be found throws, so Pro counts one <c>csat.error</c>, as the email and SMS adapters do.
/// </para>
/// </remarks>
internal sealed partial class CsatConversationSignalAdapter : ICsatConversationSignal
{
    /// <summary>The one system message type Platform answers.</summary>
    internal const string SolicitationType = WebChatCsatFrames.HintType;

    private readonly IConversationStore _conversations;
    private readonly IQueueStore _queues;
    private readonly ISurveyStore _surveys;
    private readonly ICsatWebChatTokenSigner _signer;
    private readonly ICsatWebChatSolicitationStore _solicitations;
    private readonly WebChatSessionManager _sessions;
    private readonly WebSocketWebChatTransport _transport;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CsatConversationSignalAdapter> _logger;

    public CsatConversationSignalAdapter(
        IConversationStore conversations,
        IQueueStore queues,
        ISurveyStore surveys,
        ICsatWebChatTokenSigner signer,
        ICsatWebChatSolicitationStore solicitations,
        WebChatSessionManager sessions,
        WebSocketWebChatTransport transport,
        ILogger<CsatConversationSignalAdapter> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        ArgumentNullException.ThrowIfNull(queues);
        ArgumentNullException.ThrowIfNull(surveys);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(solicitations);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(logger);
        _conversations = conversations;
        _queues = queues;
        _surveys = surveys;
        _signer = signer;
        _solicitations = solicitations;
        _sessions = sessions;
        _transport = transport;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async ValueTask SendSystemMessageAsync(
        string tenantId,
        string conversationId,
        string systemMessageType,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(conversationId);
        ArgumentException.ThrowIfNullOrEmpty(systemMessageType);

        if (!string.Equals(systemMessageType, SolicitationType, StringComparison.Ordinal))
        {
            LogOtherTypeIgnored(_logger, systemMessageType, tenantId, conversationId);
            return;
        }

        var tenant = new TenantId(tenantId);
        var conversation = EntityId.IsValid(conversationId)
            ? await _conversations.GetByIdAsync(tenant, EntityId.From(conversationId), cancellationToken).ConfigureAwait(false)
            : null;
        if (conversation is null)
            throw new InvalidOperationException(
                $"Webchat CSAT solicitation for tenant '{tenantId}': conversation '{conversationId}' not found.");

        if (WebChatConversationMetadata.SessionAddressOf(conversation) is not { } sessionAddress)
        {
            LogNoSessionAddress(_logger, tenantId, conversationId);
            return;
        }

        var queue = await CsatQueueResolver.ResolveAsync(_queues, tenant, conversation, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Webchat CSAT solicitation for tenant '{tenantId}': conversation '{conversationId}' has no CSAT queue.");
        var survey = (await _surveys.GetActiveAsync(tenant, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(s => s.Type == SurveyType.Csat)
            ?? throw new InvalidOperationException(
                $"Webchat CSAT solicitation for tenant '{tenantId}': no active CSAT survey.");

        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(_timeProvider.GetUtcNow().ToUnixTimeSeconds());
        var token = _signer.Mint(new CsatWebChatTokenPayload
        {
            TenantId = tenantId,
            SurveyId = survey.SurveyId.Value,
            QueueName = queue.Name,
            Channel = "webchat",
            ConversationId = conversationId,
            IssuedAtUnixSeconds = issuedAt.ToUnixTimeSeconds(),
        });
        if (token is null)
            return; // Csat:WebChatTokenSecret unset or short: the secret logged its one warning.

        await _solicitations.SaveAsync(
            new CsatWebChatSolicitation(
                tenantId, conversationId, sessionAddress.Address, survey.SurveyId.Value, queue.Name, token, issuedAt),
            cancellationToken).ConfigureAwait(false);

        await SendHintAsync(tenant, conversationId, sessionAddress.Address, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The token-free hint to a session of <paramref name="sessionAddress"/> on this replica, if one is here. Best
    /// effort: the visitor's next <c>csat_context_request</c> finds the recorded solicitation without it.
    /// </summary>
    private async Task SendHintAsync(TenantId tenant, string conversationId, string sessionAddress, CancellationToken ct)
    {
        var session = await _sessions.GetSessionByVisitorAddressAsync(sessionAddress).ConfigureAwait(false);
        if (session is null || session.TenantId != tenant)
            return;

        var frame = JsonSerializer.SerializeToUtf8Bytes(
            WebChatCsatHintFrame.For(conversationId), WebChatJsonContext.Default.WebChatCsatHintFrame);
        await _transport.SendFrameAsync(session.SessionId, frame, ct).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 7560, Level = LogLevel.Debug,
        Message = "Webchat CSAT seam called with system message type {Type}: nothing recorded (tenant={TenantId}, conversation={ConversationId})")]
    private static partial void LogOtherTypeIgnored(ILogger logger, string type, string tenantId, string conversationId);

    [LoggerMessage(EventId = 7561, Level = LogLevel.Warning,
        Message = "Webchat CSAT survey not offered: the conversation records no webchat session address (tenant={TenantId}, conversation={ConversationId})")]
    private static partial void LogNoSessionAddress(ILogger logger, string tenantId, string conversationId);
}
