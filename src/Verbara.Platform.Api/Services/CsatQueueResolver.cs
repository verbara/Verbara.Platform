using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// The one rule that names the queue a CSAT decision reads (csat-reaches-the-customer, design D-queue-link; spec csat
/// "CSAT queue of a conversation"): the queue Owner; else <see cref="Conversation.QueueId"/>, the last queue that owned
/// the conversation, which the store writes and never clears; else, for voice only, the queue the voice bridge stamped
/// as <see cref="VoiceStampKey"/> at the call's first connection. A conversation no queue ever owned resolves to no
/// queue. Used by <see cref="CsatConversationEndSource"/>, <see cref="CsatEmailDispatcherAdapter"/> and
/// <see cref="CsatSmsDispatcherAdapter"/>, so the end signal and the dispatch rows name the same queue.
/// </summary>
internal static class CsatQueueResolver
{
    /// <summary>
    /// Conversation metadata key of a voice call's CSAT queue id, written once by the voice bridge from the first
    /// <c>CallConnectedEvent</c>'s own queue name and never overwritten. The bridge never writes
    /// <see cref="Conversation.QueueId"/>: the store writes it by rule and contact history reads it for read scope.
    /// </summary>
    internal const string VoiceStampKey = "csatQueueId";

    /// <summary>The id of the conversation's CSAT queue under the rule above, or <see langword="null"/>.</summary>
    internal static EntityId? QueueIdOf(Conversation conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        if (conversation.Owner is { Kind: ConversationOwnerKind.Queue, OwnerId: { } ownerQueueId })
            return ownerQueueId;
        if (conversation.QueueId is { } lastQueueId)
            return lastQueueId;
        if (conversation.Channel == ChannelType.Voice
            && conversation.Metadata.TryGetValue(VoiceStampKey, out var stamped)
            && EntityId.IsValid(stamped))
        {
            return EntityId.From(stamped);
        }

        return null;
    }

    /// <summary>The conversation's CSAT queue, or <see langword="null"/> when it resolves to none or the queue is gone.</summary>
    internal static async Task<Queue?> ResolveAsync(
        IQueueStore queues, TenantId tenantId, Conversation conversation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(queues);
        return QueueIdOf(conversation) is { } queueId
            ? await queues.GetByIdAsync(tenantId, queueId, ct).ConfigureAwait(false)
            : null;
    }
}
