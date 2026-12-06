namespace Verbara.Platform.Api.Services;

/// <summary>
/// csat-reaches-the-customer (design D-voice-moment): what the <c>csat</c> arm of <see cref="StasisInboundConsumer"/>
/// asks when a marked caller enters <c>Stasis(verbara,csat,${CHANNEL(linkedid)})</c> after the agent left. The
/// implementation finds the call's conversation, waits on the agent leg's verdict, runs the wrap-up and decides; the
/// consumer then performs the decision on the channel with the ARI client the call arrived on.
/// </summary>
internal interface ICsatVoiceEntry
{
    /// <summary>Handles one entry into the survey step and says what to do with the caller's channel. Never throws but on cancellation.</summary>
    Task<CsatVoiceEntryDecision> EnterAsync(CsatVoiceEntryRequest request, CancellationToken ct);
}

/// <summary>One caller entering the survey step.</summary>
/// <param name="TenantId">The channel's <c>TENANT_ID</c>.</param>
/// <param name="LinkedId">The third <c>Stasis</c> argument: the caller channel's linked id.</param>
/// <param name="CallerChannel">The Asterisk channel name of the caller leg parked in the survey step.</param>
internal sealed record CsatVoiceEntryRequest(string TenantId, string LinkedId, string CallerChannel);

/// <summary>What the <c>csat</c> handler does with the caller's channel.</summary>
internal enum CsatVoiceEntryDecision
{
    /// <summary>The end signal was pushed: the caller stays parked until Pro runs or releases the survey, or <see cref="CsatVoiceSurvey"/>'s watchdog hangs it up.</summary>
    Surveyed,

    /// <summary>
    /// The agent leg died abnormally: leave Stasis by ARI <c>continue</c> with no arguments, so the dialplan's bare
    /// <c>Hangup()</c> ends the call with the cause the channel carries (cell 0.2b rung (g), <c>PLT-CSAT-09</c>).
    /// </summary>
    ContinueWithAgentCause,

    /// <summary>Hang the caller up with no reason: no survey follows.</summary>
    HangUp,
}

/// <summary>
/// The survey step of a marked call (csat-reaches-the-customer, design D-voice-moment; spec "Voice survey entry after
/// the agent leaves", "Voice survey waits for the agent leg's verdict", "Transferred calls are not surveyed"): the
/// bridge finds the conversation, waits on the agent leg's verdict and runs the wrap-up
/// (<see cref="VoiceConversationBridge.EnterCsatStepAsync"/>); this class decides what happens to the caller and, for a
/// normal agent hangup, pushes the end signal (<see cref="CsatConversationEndSource.PushVoiceSignalAsync"/>). Pro then
/// runs or releases the survey through the host's <c>ICsatVoiceSurvey</c>.
/// </summary>
internal sealed partial class CsatVoiceEntry(
    VoiceConversationBridge bridge, CsatConversationEndSource endSource, ILogger<CsatVoiceEntry> logger) : ICsatVoiceEntry
{
    public async Task<CsatVoiceEntryDecision> EnterAsync(CsatVoiceEntryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var step = await bridge.EnterCsatStepAsync(request.TenantId, request.LinkedId, request.CallerChannel, ct)
                .ConfigureAwait(false);
            switch (step.Outcome)
            {
                case CsatStepOutcome.NoConversation:
                    LogNoConversation(request.CallerChannel, request.TenantId, request.LinkedId);
                    return CsatVoiceEntryDecision.HangUp;
                case CsatStepOutcome.NotAnswered:
                    LogNotInProgress(request.CallerChannel, step.Conversation!.ConversationId.Value, step.Conversation.State.ToString());
                    return CsatVoiceEntryDecision.HangUp;
                case CsatStepOutcome.AbnormalAgentDeath:
                    LogAbnormal(request.CallerChannel, step.Conversation!.ConversationId.Value);
                    return CsatVoiceEntryDecision.ContinueWithAgentCause;
                case CsatStepOutcome.Transferred:
                    LogTransferred(request.CallerChannel, step.Conversation!.ConversationId.Value);
                    return CsatVoiceEntryDecision.HangUp;
            }

            var conversation = step.Conversation!;
            if (await endSource.PushVoiceSignalAsync(conversation, request.CallerChannel, ct).ConfigureAwait(false))
                return CsatVoiceEntryDecision.Surveyed;

            LogNoSignal(request.CallerChannel, conversation.ConversationId.Value);
            return CsatVoiceEntryDecision.HangUp;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (CsatStepFailedException ex) when (ex.AgentLegAbnormal)
        {
            // The agent leg died abnormally and the wrap-up then failed: the call still ends with the agent leg's cause
            // (ARI continue to the bare Hangup()), never with the 16 an ARI hangup would write (verifier P3).
            LogEntryFailedAbnormal(request.CallerChannel, request.LinkedId, ex.Message, ex);
            return CsatVoiceEntryDecision.ContinueWithAgentCause;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogEntryFailed(request.CallerChannel, request.LinkedId, ex.Message, ex);
            return CsatVoiceEntryDecision.HangUp;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[CSAT] Channel {Channel} entered the survey step but tenant {TenantId} has no voice conversation with linked id {LinkedId}; hanging up, no survey.")]
    private partial void LogNoConversation(string channel, string tenantId, string linkedId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[CSAT] Channel {Channel} entered the survey step but conversation {ConversationId} is {State}, not in progress; hanging up, no survey.")]
    private partial void LogNotInProgress(string channel, string conversationId, string state);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[CSAT] Channel {Channel}: the agent leg of conversation {ConversationId} died abnormally; no survey, the call ends with the agent leg's cause.")]
    private partial void LogAbnormal(string channel, string conversationId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[CSAT] Channel {Channel}: conversation {ConversationId} was blind-transferred; no survey, hanging up.")]
    private partial void LogTransferred(string channel, string conversationId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[CSAT] Channel {Channel}: no end signal could be built for conversation {ConversationId}; hanging up, no survey.")]
    private partial void LogNoSignal(string channel, string conversationId);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "[CSAT] Channel {Channel} (linked id {LinkedId}): the survey step failed: {Reason}; hanging up.")]
    private partial void LogEntryFailed(string channel, string linkedId, string reason, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "[CSAT] Channel {Channel} (linked id {LinkedId}): the survey step failed after an abnormal agent-leg verdict: {Reason}; the call ends with the agent leg's cause.")]
    private partial void LogEntryFailedAbnormal(string channel, string linkedId, string reason, Exception ex);
}
