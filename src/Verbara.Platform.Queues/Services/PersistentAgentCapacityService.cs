using System.Collections.Concurrent;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;

namespace Verbara.Platform.Queues.Services;

/// <summary>
/// Wraps the in-memory <see cref="InMemoryAgentCapacityService"/> with write-through persistence
/// via <see cref="IAgentCapacityStore"/>. On each tenant's first use, reconciles that tenant's in-memory
/// state against the conversations its agents hold, to recover from server restarts (#478).
/// </summary>
public sealed class PersistentAgentCapacityService : IAgentCapacityService
{
    private readonly InMemoryAgentCapacityService _inner;
    private readonly IAgentCapacityStore _store;
    private readonly IConversationStore _conversationStore;

    // One reconcile per tenant (#478): the entry holds the tenant's in-flight or completed reconcile, so every
    // first use of a tenant awaits the same run. A run that fails is removed, and the next use runs it again.
    private readonly ConcurrentDictionary<TenantId, Lazy<Task>> _reconciles = new();

    public PersistentAgentCapacityService(
        IAgentCapacityResolver resolver,
        IAgentCapacityStore store,
        IConversationStore conversationStore)
    {
        // W6 — the inner resolves EFFECTIVE capacity via the resolver (tenant default +
        // per-agent override), pools the chat family, and relies on the resolver's null return
        // as the single phantom-agent existence signal (one agent read, no double-fetch).
        _inner = new InMemoryAgentCapacityService(resolver);
        _store = store;
        _conversationStore = conversationStore;
    }

    public async Task<bool> HasCapacityAsync(TenantId tenantId, EntityId agentId, ChannelType channel, CancellationToken ct)
    {
        await EnsureReconciledAsync(tenantId, ct).ConfigureAwait(false);
        return await _inner.HasCapacityAsync(tenantId, agentId, channel, ct).ConfigureAwait(false);
    }

    public async Task ReserveAsync(TenantId tenantId, EntityId agentId, ChannelType channel, CancellationToken ct)
    {
        await EnsureReconciledAsync(tenantId, ct).ConfigureAwait(false);
        await _inner.ReserveAsync(tenantId, agentId, channel, ct).ConfigureAwait(false);
        await PersistCurrentLoadsAsync(tenantId, agentId, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryReserveAsync(TenantId tenantId, EntityId agentId, ChannelType channel, CancellationToken ct)
    {
        await EnsureReconciledAsync(tenantId, ct).ConfigureAwait(false);
        if (!await _inner.TryReserveAsync(tenantId, agentId, channel, ct).ConfigureAwait(false))
            return false;

        try
        {
            await PersistCurrentLoadsAsync(tenantId, agentId, ct).ConfigureAwait(false);
        }
        catch
        {
            // Nothing stays reserved when the call fails: undo the in-memory unit (the store row is rewritten by the
            // next successful write or the restart reconcile).
            await _inner.ReleaseAsync(tenantId, agentId, channel, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        return true;
    }

    public async Task ReleaseAsync(TenantId tenantId, EntityId agentId, ChannelType channel, CancellationToken ct)
    {
        await EnsureReconciledAsync(tenantId, ct).ConfigureAwait(false);
        await _inner.ReleaseAsync(tenantId, agentId, channel, ct).ConfigureAwait(false);
        await PersistCurrentLoadsAsync(tenantId, agentId, ct).ConfigureAwait(false);
    }

    public async Task<int> GetCurrentLoadAsync(TenantId tenantId, EntityId agentId, ChannelType channel, CancellationToken ct)
    {
        await EnsureReconciledAsync(tenantId, ct).ConfigureAwait(false);
        return await _inner.GetCurrentLoadAsync(tenantId, agentId, channel, ct).ConfigureAwait(false);
    }

    private Task EnsureReconciledAsync(TenantId tenantId, CancellationToken ct)
    {
        var entry = _reconciles.GetOrAdd(
            tenantId,
            static (tenant, self) => new Lazy<Task>(() => self.ReconcileAsync(tenant, CancellationToken.None)),
            this);
        return entry.Value.IsCompletedSuccessfully ? Task.CompletedTask : AwaitReconcileAsync(tenantId, entry, ct);
    }

    private async Task AwaitReconcileAsync(TenantId tenantId, Lazy<Task> entry, CancellationToken ct)
    {
        try
        {
            // The run itself ignores the caller's token (other callers share it); a cancelled caller stops waiting.
            await entry.Value.WaitAsync(ct).ConfigureAwait(false);
        }
        catch when (entry.Value.IsFaulted || entry.Value.IsCanceled)
        {
            // Remove only this failed run, never a newer one another caller already started.
            _reconciles.TryRemove(new KeyValuePair<TenantId, Lazy<Task>>(tenantId, entry));
            throw;
        }
    }

    private async Task ReconcileAsync(TenantId tenantId, CancellationToken ct)
    {
        // Count every conversation an agent holds, per agent per channel. Active, OnHold and Consulting each
        // hold one unit of the agent's capacity (#478) — ConversationStateMachine.FailoverWorkStates.
        var loads = new Dictionary<(string AgentId, ChannelType Channel), int>();

        foreach (var state in ConversationStateMachine.FailoverWorkStates)
        {
            var conversations = await _conversationStore
                .ListByStateAsync(tenantId, state, 10_000, ct)
                .ConfigureAwait(false);

            var heldByAgent = conversations
                .Where(c => c.Owner is { Kind: ConversationOwnerKind.Agent, OwnerId: not null })
                .Select(c => (AgentId: c.Owner!.OwnerId!.Value.Value, c.Channel));

            foreach (var key in heldByAgent)
                loads[key] = loads.GetValueOrDefault(key) + 1;
        }

        // Persist the reconciled values BEFORE applying them in memory: a failure here leaves memory untouched,
        // so the retry the next use runs cannot count a conversation twice (the upserts write absolute values).
        var agentRecords = new Dictionary<string, AgentCapacityRecord>();
        foreach (var ((agentIdStr, channel), count) in loads)
        {
            if (!agentRecords.TryGetValue(agentIdStr, out var record))
            {
                record = new AgentCapacityRecord
                {
                    TenantId = tenantId.Value,
                    AgentId = agentIdStr,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                agentRecords[agentIdStr] = record;
            }

            switch (channel)
            {
                case ChannelType.Voice:
                    record.VoiceLoad = count;
                    break;
                case ChannelType.WhatsApp:
                case ChannelType.WebChat:
                case ChannelType.Messenger:
                case ChannelType.Instagram:
                case ChannelType.Telegram:
                case ChannelType.Twitter:
                case ChannelType.Video:
                case ChannelType.Rcs:
                    record.ChatLoad += count;
                    break;
                case ChannelType.Email:
                    record.EmailLoad = count;
                    break;
                case ChannelType.Sms:
                    record.SmsLoad = count;
                    break;
            }
        }

        foreach (var record in agentRecords.Values)
        {
            await _store.UpsertAsync(record, ct).ConfigureAwait(false);
        }

        // Set in-memory capacity to match actual ownership. W6 — the inner ReserveAsync
        // normalizes each raw chat-family channel onto the canonical WebChat bucket, so
        // these per-raw-channel reserves funnel into the same pooled slot the live gate reads.
        foreach (var ((agentIdStr, channel), count) in loads)
        {
            var agentId = EntityId.From(agentIdStr);
            for (var i = 0; i < count; i++)
            {
                await _inner.ReserveAsync(tenantId, agentId, channel, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task PersistCurrentLoadsAsync(TenantId tenantId, EntityId agentId, CancellationToken ct)
    {
        var voice = await _inner.GetCurrentLoadAsync(tenantId, agentId, ChannelType.Voice, ct).ConfigureAwait(false);
        // W6 — WebChat is the canonical chat bucket; the inner pools every chat-family channel
        // here, so this single read returns the POOLED chat total (not just WebChat-typed work).
        var chat = await _inner.GetCurrentLoadAsync(tenantId, agentId, ChannelType.WebChat, ct).ConfigureAwait(false);
        var email = await _inner.GetCurrentLoadAsync(tenantId, agentId, ChannelType.Email, ct).ConfigureAwait(false);
        var sms = await _inner.GetCurrentLoadAsync(tenantId, agentId, ChannelType.Sms, ct).ConfigureAwait(false);

        await _store.UpsertAsync(new AgentCapacityRecord
        {
            TenantId = tenantId.Value,
            AgentId = agentId.Value,
            VoiceLoad = voice,
            ChatLoad = chat,
            EmailLoad = email,
            SmsLoad = sms,
            UpdatedAt = DateTimeOffset.UtcNow,
        }, ct).ConfigureAwait(false);
    }
}
