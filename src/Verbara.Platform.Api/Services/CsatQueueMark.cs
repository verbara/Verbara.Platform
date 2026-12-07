using Verbara.Platform.Queues;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// csat-reaches-the-customer (design D-voice-moment, spec "Calls on a CSAT queue are marked at queue entry"): the two
/// channel variables Platform sets on a call it sends to <c>[stasis-queue]</c> for a queue whose CSAT is enabled.
/// <c>[stasis-queue]</c> runs <c>Queue(${QUEUE_NAME},${CSAT_QOPTS})</c>; option <c>c</c> lets a marked caller continue
/// in the dialplan when the agent hangs up, and <c>CSAT_OFFER=1</c> sends it on to
/// <c>Stasis(verbara,csat,${CHANNEL(linkedid)})</c>. An unmarked call carries neither variable and runs
/// <c>Queue</c> with no options, the shipped behaviour. The inbound, campaign and callback paths mark by the queue's
/// config; a blind transfer of kind <c>queue</c> clears both (design D-overlap).
/// </summary>
internal static class CsatQueueMark
{
    /// <summary>Channel variable that sends a caller who continues after <c>Queue</c> into the survey step.</summary>
    public const string OfferVariable = "CSAT_OFFER";

    /// <summary>Channel variable <c>[stasis-queue]</c> passes as the options of <c>Queue</c>.</summary>
    public const string QueueOptionsVariable = "CSAT_QOPTS";

    /// <summary>Value of <see cref="OfferVariable"/> on a marked call.</summary>
    public const string OfferValue = "1";

    /// <summary>Value of <see cref="QueueOptionsVariable"/> on a marked call: continue in the dialplan when the callee hangs up.</summary>
    public const string QueueOptionsValue = "c";

    /// <summary>True when a call entering <paramref name="queue"/> is marked: the queue's CSAT is enabled.</summary>
    public static bool Applies(Queue queue) => queue.Csat is { Enabled: true };
}
