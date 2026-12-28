using System.Collections.Concurrent;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Api.Tests.Sse;

/// <summary>
/// Forwards every member to the real conversation store, with two test controls for the live-stream suites
/// (contact-history-opens-by-assignment task 1.9, design D17):
/// <list type="bullet">
/// <item><see cref="Hide"/>: <see cref="GetByIdAsync"/> answers <see langword="null"/> for a chosen conversation, the
/// "conversation cannot be loaded" case of a publisher, while the inbound pipeline (which never reads by id) still
/// stores its messages.</item>
/// <item><see cref="Detached"/>: every read returns a copy and every write stores a copy, as the Postgres store builds a
/// new object per read (spec audit F2). The in-memory store hands every caller the stored reference, which hides a
/// stamp taken from a stale pre-transfer object.</item>
/// </list>
/// </summary>
internal sealed class ProbeConversationStore(IConversationStore inner, bool detached) : IConversationStore
{
    private readonly ConcurrentDictionary<EntityId, byte> _hidden = new();
    private readonly ConcurrentDictionary<EntityId, Action<Conversation?, CancellationToken>> _onRead = new();
    private readonly ConcurrentDictionary<EntityId, Func<Conversation, Task>> _beforeSave = new();

    public bool Detached { get; } = detached;

    /// <summary>From now on <see cref="GetByIdAsync"/> answers <see langword="null"/> for <paramref name="conversationId"/>.</summary>
    public void Hide(EntityId conversationId) => _hidden[conversationId] = 0;

    /// <summary>
    /// From now on <see cref="GetByIdAsync"/> of <paramref name="conversationId"/> runs <paramref name="onRead"/> on the row
    /// it read (and the token it was given) before answering; <paramref name="onRead"/> may throw, as a failed read does.
    /// </summary>
    public void OnRead(EntityId conversationId, Action<Conversation?, CancellationToken> onRead) =>
        _onRead[conversationId] = onRead;

    private Conversation? Out(Conversation? c) => Detached ? Copy(c) : c;

    private async Task<IReadOnlyList<Conversation>> OutAll(Task<IReadOnlyList<Conversation>> read)
    {
        var rows = await read;
        return Detached ? [.. rows.Select(r => Copy(r)!)] : rows;
    }

    public async Task<Conversation?> GetByIdAsync(TenantId tenantId, EntityId conversationId, CancellationToken ct)
    {
        if (_hidden.ContainsKey(conversationId))
            return null;
        var row = Out(await inner.GetByIdAsync(tenantId, conversationId, ct));
        if (_onRead.TryGetValue(conversationId, out var onRead))
            onRead(row, ct);
        return row;
    }

    public async Task<PagedResult<Conversation>> ListAsync(TenantId tenantId, ConversationQuery query, CancellationToken ct)
    {
        var page = await inner.ListAsync(tenantId, query, ct);
        return Detached
            ? new PagedResult<Conversation>([.. page.Items.Select(c => Copy(c)!)], page.TotalCount, page.Page, page.PageSize)
            : page;
    }

    /// <summary>
    /// From now on every <see cref="SaveAsync"/> of <paramref name="conversationId"/> first awaits
    /// <paramref name="beforeSave"/> with the row about to be saved (rescue-callback-follows-the-dial-outcome task 2.4: a
    /// competing writer runs between a caller's load and its save).
    /// </summary>
    public void BeforeSave(EntityId conversationId, Func<Conversation, Task> beforeSave) =>
        _beforeSave[conversationId] = beforeSave;

    public async Task SaveAsync(Conversation conversation, CancellationToken ct)
    {
        if (_beforeSave.TryGetValue(conversation.ConversationId, out var beforeSave))
            await beforeSave(conversation);
        await inner.SaveAsync(Detached ? Copy(conversation)! : conversation, ct);
    }

    public async Task<Conversation?> FindActiveByContactAsync(TenantId tenantId, EntityId contactId, ChannelType channel, CancellationToken ct) =>
        Out(await inner.FindActiveByContactAsync(tenantId, contactId, channel, ct));

    public async Task<Conversation?> FindByVoiceLinkedIdAsync(TenantId tenantId, string voiceLinkedId, CancellationToken ct) =>
        Out(await inner.FindByVoiceLinkedIdAsync(tenantId, voiceLinkedId, ct));

    public async Task<Conversation?> FindByVoiceLinkedIdAcrossTenantsAsync(string voiceLinkedId, CancellationToken ct) =>
        Out(await inner.FindByVoiceLinkedIdAcrossTenantsAsync(voiceLinkedId, ct));

    public async Task<Conversation?> FindByIdAcrossTenantsAsync(EntityId conversationId, CancellationToken ct) =>
        Out(await inner.FindByIdAcrossTenantsAsync(conversationId, ct));

    public Task<PagedResult<ContactConversationSummary>> ListContactSummariesAsync(
        TenantId tenantId, EntityId contactId, EntityId? ownedByAgentId, int page, int pageSize, CancellationToken ct) =>
        inner.ListContactSummariesAsync(tenantId, contactId, ownedByAgentId, page, pageSize, ct);
    public Task<EntityId?> FindLastAgentOwnerAsync(TenantId tenantId, EntityId contactId, DateTimeOffset since, CancellationToken ct) =>
        inner.FindLastAgentOwnerAsync(tenantId, contactId, since, ct);

    public Task<bool> HoldsOpenConversationOfContactAsync(TenantId tenantId, EntityId contactId, EntityId agentId, CancellationToken ct) =>
        inner.HoldsOpenConversationOfContactAsync(tenantId, contactId, agentId, ct);

    public Task<IReadOnlyList<Conversation>> ListByContactAsync(TenantId tenantId, EntityId contactId, CancellationToken ct) =>
        OutAll(inner.ListByContactAsync(tenantId, contactId, ct));

    public Task<IReadOnlyList<Conversation>> ListQueuedAsync(TenantId tenantId, int limit, CancellationToken ct) =>
        OutAll(inner.ListQueuedAsync(tenantId, limit, ct));

    public async Task<IReadOnlyList<Conversation>> ListByStateAsync(TenantId tenantId, ConversationState state, int limit, CancellationToken ct)
    {
        var rows = await OutAll(inner.ListByStateAsync(tenantId, state, limit, ct));
        if (state == ConversationState.WrapUp)
            await AfterWrapUpListedAsync();
        return rows;
    }

    /// <summary>
    /// From now on, every list of the wrap-up timeout pass (<see cref="ListExpiredWrapUpAsync"/>, or a
    /// <see cref="ListByStateAsync"/> of <see cref="ConversationState.WrapUp"/>) first reads its rows and then awaits
    /// <paramref name="afterList"/> before answering (rescue-callback-follows-the-dial-outcome task 2.8: a human close
    /// lands between the pass's read and its closes).
    /// </summary>
    public void AfterWrapUpList(Func<Task> afterList) => _afterWrapUpList = afterList;

    private Func<Task>? _afterWrapUpList;

    private Task AfterWrapUpListedAsync() => _afterWrapUpList?.Invoke() ?? Task.CompletedTask;

    public Task<IReadOnlyList<Conversation>> ListFailoverWorkByOwnerAsync(TenantId tenantId, EntityId agentId, CancellationToken ct) =>
        OutAll(inner.ListFailoverWorkByOwnerAsync(tenantId, agentId, ct));

    public async Task<IReadOnlyList<Conversation>> ListPendingCallbackEvalAsync(CancellationToken ct)
    {
        var rows = await OutAll(inner.ListPendingCallbackEvalAsync(ct));
        return EvaluateFirst is { } first ? [.. rows.OrderBy(c => c.ConversationId == first ? 0 : 1)] : rows;
    }

    /// <summary>
    /// When set, <see cref="ListPendingCallbackEvalAsync"/> lists this conversation first. No store orders that list, so a
    /// rescue sweep may evaluate two originals in either order (rescue-callback-follow-ups task 2.1).
    /// </summary>
    public EntityId? EvaluateFirst { get; set; }

    public Task<IReadOnlyList<Conversation>> ListCallbackStuckAsync(TenantId tenantId, CancellationToken ct) =>
        OutAll(inner.ListCallbackStuckAsync(tenantId, ct));

    /// <summary>
    /// Runs before every <see cref="TryApplyRescueStepAsync"/> reaches the store; it may throw, as a store blip does
    /// (rescue-callback-follow-ups task 1.2).
    /// </summary>
    public Action? BeforeRescueStep { get; set; }

    /// <summary>
    /// Runs after every <see cref="TryApplyRescueStepAsync"/> the store returned from; when it throws, the step is committed
    /// and its caller sees a failed write, as when the connection drops after the server committed.
    /// </summary>
    public Action? AfterRescueStep { get; set; }

    /// <summary>Runs before every <see cref="TryLinkRescueRowAsync"/> reaches the store; it may throw, as a store blip does.</summary>
    public Action? BeforeRescueLink { get; set; }

    private int _rescueLinks;

    /// <summary>How many <see cref="TryLinkRescueRowAsync"/> calls wrote a link.</summary>
    public int RescueLinks => Volatile.Read(ref _rescueLinks);

    public async Task<bool> TryApplyRescueStepAsync(TenantId tenantId, EntityId conversationId, RescueStepExpectation expected, RescueStepChange change, CancellationToken ct)
    {
        BeforeRescueStep?.Invoke();
        var won = await inner.TryApplyRescueStepAsync(tenantId, conversationId, expected, change, ct);
        AfterRescueStep?.Invoke();
        return won;
    }

    public Task<IReadOnlyList<Conversation>> ListInactiveAsync(TenantId tenantId, IReadOnlyCollection<ConversationState> states, DateTimeOffset cutoff, int limit, CancellationToken ct) =>
        OutAll(inner.ListInactiveAsync(tenantId, states, cutoff, limit, ct));

    public Task<Conversation?> FindOpenBySessionAddressAsync(TenantId tenantId, EntityId contactId, ChannelAddress sessionAddress, CancellationToken ct) => inner.FindOpenBySessionAddressAsync(tenantId, contactId, sessionAddress, ct);
    public Task<int> CountOpenByContactAsync(TenantId tenantId, EntityId contactId, ChannelType channel, CancellationToken ct) => inner.CountOpenByContactAsync(tenantId, contactId, channel, ct);
    public Task<RescueReturnLookup?> FindOpenOutsideRescueChainAsync(TenantId tenantId, EntityId contactId, EntityId originalId, DateTimeOffset droppedAt, CancellationToken ct) =>
        inner.FindOpenOutsideRescueChainAsync(tenantId, contactId, originalId, droppedAt, ct);
    public Task<DateTimeOffset?> FindLastInboundAtAsync(TenantId tenantId, EntityId contactId, ChannelType channel, CancellationToken ct) => inner.FindLastInboundAtAsync(tenantId, contactId, channel, ct);
    public Task<int> DeleteByContactAsync(TenantId tenantId, EntityId contactId, CancellationToken ct) => inner.DeleteByContactAsync(tenantId, contactId, ct);
    public Task<bool> DeleteIfNoMessagesAsync(TenantId tenantId, EntityId conversationId, CancellationToken ct) => inner.DeleteIfNoMessagesAsync(tenantId, conversationId, ct);
    public async Task<bool> TryLinkRescueRowAsync(TenantId tenantId, EntityId rescueId, string voiceLinkedId, CancellationToken ct)
    {
        BeforeRescueLink?.Invoke();
        var linked = await inner.TryLinkRescueRowAsync(tenantId, rescueId, voiceLinkedId, ct);
        if (linked)
            Interlocked.Increment(ref _rescueLinks);
        return linked;
    }

    /// <summary>Runs before every removal of a rescue row; it may throw, as a removal the store refuses does.</summary>
    public Action? BeforeRescueRemoval { get; set; }

    public Task<bool> TryRemoveRescueRowAsync(TenantId tenantId, EntityId rescueId, IReadOnlyCollection<ConversationState> allowedStates, bool requireUnlinked, CancellationToken ct)
    {
        BeforeRescueRemoval?.Invoke();
        return inner.TryRemoveRescueRowAsync(tenantId, rescueId, allowedStates, requireUnlinked, ct);
    }

    public Task<int> DeleteClosedBeforeAsync(TenantId tenantId, DateTimeOffset cutoff, CancellationToken ct) => inner.DeleteClosedBeforeAsync(tenantId, cutoff, ct);
    public Task<bool> TryConditionalCloseWrapUpAsync(TenantId tenantId, EntityId conversationId, DateTimeOffset now, CancellationToken ct) => inner.TryConditionalCloseWrapUpAsync(tenantId, conversationId, now, ct);
    public async Task<IReadOnlyList<Conversation>> ListExpiredWrapUpAsync(TenantId tenantId, DateTimeOffset idleBefore, int limit, CancellationToken ct)
    {
        var rows = await OutAll(inner.ListExpiredWrapUpAsync(tenantId, idleBefore, limit, ct));
        await AfterWrapUpListedAsync();
        return rows;
    }

    public Task<bool> TryTimeoutCloseWrapUpAsync(TenantId tenantId, EntityId conversationId, DateTimeOffset now, CancellationToken ct) => inner.TryTimeoutCloseWrapUpAsync(tenantId, conversationId, now, ct);
    public Task<bool> TryCommitWrapUpAsync(TenantId tenantId, EntityId conversationId, EntityId ownerAgentId, DateTimeOffset now, CancellationToken ct) => inner.TryCommitWrapUpAsync(tenantId, conversationId, ownerAgentId, now, ct);
    public Task<int> CountActiveWorkAsync(TenantId tenantId, EntityId agentId, CancellationToken ct) => inner.CountActiveWorkAsync(tenantId, agentId, ct);
    public Task<InactivityCloseOutcome?> TryCloseInactiveAsync(TenantId tenantId, InactivityCloseRequest request, CancellationToken ct) => inner.TryCloseInactiveAsync(tenantId, request, ct);
    public Task<bool> TryClaimForInboundAsync(TenantId tenantId, EntityId conversationId, DateTimeOffset now, CancellationToken ct) => inner.TryClaimForInboundAsync(tenantId, conversationId, now, ct);
    public Task<bool> TryCloseResolvedForReplyAsync(TenantId tenantId, EntityId conversationId, DateTimeOffset now, CancellationToken ct) => inner.TryCloseResolvedForReplyAsync(tenantId, conversationId, now, ct);
    public Task<bool> TryClaimForSendAsync(TenantId tenantId, EntityId conversationId, DateTimeOffset now, bool advanceClock, CancellationToken ct) => inner.TryClaimForSendAsync(tenantId, conversationId, now, advanceClock, ct);
    public Task<int> ReconcileLastMessageAtAsync(TenantId tenantId, CancellationToken ct) => inner.ReconcileLastMessageAtAsync(tenantId, ct);

    /// <summary>A copy that shares nothing mutable with <paramref name="c"/>, as a Postgres read builds one.</summary>
    internal static Conversation? Copy(Conversation? c)
    {
        if (c is null)
            return null;
        var copy = new Conversation
        {
            ConversationId = c.ConversationId,
            TenantId = c.TenantId,
            ContactId = c.ContactId,
            Channel = c.Channel,
            Owner = c.Owner,
            State = c.State,
            CaseId = c.CaseId,
            CreatedAt = c.CreatedAt,
            ClosedAt = c.ClosedAt,
            UpdatedAt = c.UpdatedAt,
            CreatedBy = c.CreatedBy,
            UpdatedBy = c.UpdatedBy,
            VoiceLinkedId = c.VoiceLinkedId,
            QueuePriority = c.QueuePriority,
            LastMessageAt = c.LastMessageAt,
            QueueId = c.QueueId,
        };
        foreach (var kv in c.Metadata)
            copy.SetMetadata(kv.Key, kv.Value);
        foreach (var session in c.Sessions)
            copy.AddSession(session);
        return copy;
    }
}
