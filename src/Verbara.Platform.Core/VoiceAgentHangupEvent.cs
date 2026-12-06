namespace Verbara.Platform.Core;

/// <summary>
/// Raised once per answered voice call when its agent leg ends (csat-completion, Platform/ADR-0020; reshaped by
/// csat-reaches-the-customer, spec "Voice agent-hangup domain event"), with the existing <c>IsAbnormalAgentHangup</c>
/// verdict. A call marked for CSAT publishes it when its caller enters <c>Stasis(verbara,csat,…)</c>, after the
/// agent-leg wait, with the caller up (<see cref="CallerUp"/> <c>true</c>); any other answered call publishes it from
/// <c>VoiceConversationBridge.OnCallEndedAsync</c> with the caller not up. A voice-CSAT consumer acts only on an
/// event whose caller is up: a clean hangup (<see cref="Abnormal"/> <c>false</c>) is a candidate to survey; an
/// abnormal leg death (<see cref="Abnormal"/> <c>true</c>) is not surveyed.
/// </summary>
/// <remarks>
/// In-process only — carried on the <see cref="PlatformEventBus"/> (not serialized over the wire), so
/// it needs no <c>[JsonSerializable]</c> registration. It is published inside the bridge's
/// leader-gated, per-call-stripe-locked handler, so it inherits the exactly-once-cluster-wide
/// guarantee. Reflection-free (Native AOT, Platform/ADR-0022).
/// </remarks>
/// <param name="TenantId">The tenant the call belongs to.</param>
/// <param name="ConversationId">The tracked voice conversation id.</param>
/// <param name="QueueName">The originating queue name (empty when it could not be resolved).</param>
/// <param name="Abnormal">
/// The <c>IsAbnormalAgentHangup</c> verdict: <c>true</c> when the agent leg died abnormally (a
/// non-normal cause and the agent left first/together, or the caller was still present); <c>false</c>
/// for a clean hangup or when there is not enough evidence to claim abnormal (conservative default).
/// </param>
/// <param name="HangupAt">The instant the agent's hangup was handled.</param>
/// <param name="CallerChannel">The caller leg's Asterisk channel name, empty when it is not known.</param>
/// <param name="CallerUp">Whether the caller leg was still up when the event was published.</param>
public sealed record VoiceAgentHangupEvent(
    string TenantId,
    string ConversationId,
    string QueueName,
    bool Abnormal,
    DateTimeOffset HangupAt,
    string CallerChannel = "",
    bool CallerUp = false)
    : PlatformEvent(TenantId, "voice.agent_hangup", HangupAt);
