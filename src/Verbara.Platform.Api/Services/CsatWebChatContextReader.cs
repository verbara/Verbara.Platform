using Verbara.Platform.Channels.WebChat;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Answers a visitor's <c>csat_context_request</c> frame (csat-reaches-the-customer, design D-webchat; spec csat
/// "Webchat CSAT context reaches the visitor over its socket"): the newest pending solicitation recorded for the
/// session's own address (<see cref="WebChatSession.CustomerAddress"/>) in its tenant, whatever the session's current
/// conversation, as the <c>csat_context</c> frame; <c>"context": null</c> when there is none.
/// </summary>
/// <remarks>
/// The lookup never keys on <see cref="WebChatSession.ConversationId"/>: a visitor message after the close opens a new
/// conversation and re-points the session, and the survey of the closed one must still be found (audit round 2, F2).
/// While <c>Csat:WebChatTokenSecret</c> is unset or short every request answers <c>null</c>, since no token recorded
/// earlier would be accepted by the capture.
/// </remarks>
internal sealed class CsatWebChatContextReader
{
    private readonly ICsatWebChatSolicitationStore _solicitations;
    private readonly CsatWebChatTokenSecret _secret;
    private readonly TimeProvider _timeProvider;

    public CsatWebChatContextReader(
        ICsatWebChatSolicitationStore solicitations, CsatWebChatTokenSecret secret, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(solicitations);
        ArgumentNullException.ThrowIfNull(secret);
        _solicitations = solicitations;
        _secret = secret;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The <c>csat_context</c> frame answering <paramref name="session"/>'s request.</summary>
    public async Task<WebChatCsatContextFrame> ReadAsync(WebChatSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_secret.Key is null)
            return WebChatCsatContextFrame.For(null);

        var pending = await _solicitations
            .FindPendingAsync(session.TenantId, session.CustomerAddress.Address, _timeProvider.GetUtcNow(), ct)
            .ConfigureAwait(false);

        return WebChatCsatContextFrame.For(pending is null
            ? null
            : new WebChatCsatContext(
                pending.ResponseToken,
                pending.SurveyId,
                SurveyQuestionIds.CsatRating,
                "webchat",
                pending.QueueName,
                pending.ConversationId));
    }
}
