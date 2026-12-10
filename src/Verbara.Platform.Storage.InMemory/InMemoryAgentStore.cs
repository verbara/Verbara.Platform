using System.Collections.Concurrent;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;

namespace Verbara.Platform.Storage.InMemory;

internal sealed class InMemoryAgentStore : IAgentStore
{
    private readonly ConcurrentDictionary<(TenantId, EntityId), Agent> _items = new();

    // supervisors-read-the-agent-roster (design D3): the state each agent was last saved with and its stamp. The store
    // keeps the caller's instance, so it cannot read a previous state off the entity it is handed.
    private readonly Dictionary<(TenantId, EntityId), (AgentState State, DateTimeOffset? ChangedAt)> _savedStates = [];
    private readonly TimeProvider _time;

    public InMemoryAgentStore() : this(TimeProvider.System) { }

    public InMemoryAgentStore(TimeProvider time) => _time = time ?? throw new ArgumentNullException(nameof(time));

    // Serialises the uniqueness check with the write, as the unique index does in Postgres.
    private readonly Lock _writeLock = new();

    public Task<Agent?> GetByIdAsync(TenantId tenantId, EntityId agentId, CancellationToken ct)
    {
        _items.TryGetValue((tenantId, agentId), out var item);
        return Task.FromResult(item);
    }

    public Task<IReadOnlyList<Agent>> GetByIdsAsync(TenantId tenantId, IReadOnlyCollection<EntityId> agentIds, CancellationToken ct)
    {
        var idSet = agentIds.ToHashSet();
        IReadOnlyList<Agent> result = _items.Values
            .Where(a => a.TenantId == tenantId && idSet.Contains(a.AgentId))
            .ToList();
        return Task.FromResult(result);
    }

    public Task<Agent?> GetByUserIdAsync(TenantId tenantId, EntityId userId, CancellationToken ct)
    {
        var result = _items.Values.FirstOrDefault(a =>
            a.TenantId == tenantId &&
            a.UserId == userId);

        return Task.FromResult(result);
    }

    public Task<Agent?> GetByExtensionAsync(TenantId tenantId, string extension, CancellationToken ct)
    {
        var result = _items.Values.FirstOrDefault(a =>
            a.TenantId == tenantId &&
            a.Extension == extension);

        return Task.FromResult(result);
    }

    public Task<PagedResult<Agent>> ListAsync(TenantId tenantId, AgentQuery query, CancellationToken ct)
    {
        var filtered = _items.Values
            .Where(a => a.TenantId == tenantId)
            .Where(a => query.State == null || a.State == query.State)
            .Where(a => query.TeamId == null || a.TeamId == query.TeamId)
            .ToList();

        var totalCount = filtered.Count;
        var offset = (query.Page - 1) * query.PageSize;
        var items = filtered.Skip(offset).Take(query.PageSize).ToList();

        return Task.FromResult(new PagedResult<Agent>(items, totalCount, query.Page, query.PageSize));
    }

    public Task<IReadOnlyList<Agent>> ListPageAfterAsync(TenantId tenantId, EntityId? afterAgentId, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        // Ordinal order on agent_id: consistent with itself, which is all a keyset walk needs (design D2).
        string? after = afterAgentId is { } afterId ? afterId.Value : null;
        IReadOnlyList<Agent> page = _items.Values
            .Where(a => a.TenantId == tenantId)
            .Where(a => after is null || string.CompareOrdinal(a.AgentId.Value, after) > 0)
            .OrderBy(a => a.AgentId.Value, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
        return Task.FromResult(page);
    }

    public Task SaveAsync(Agent agent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        lock (_writeLock)
        {
            // licensed-agent-metering (D3) — mirrors ux_agents_tenant_user: a user owns at most one
            // agent per tenant, so a second agent for the same user is refused and nothing is written.
            if (_items.Values.Any(a => a.TenantId == agent.TenantId && a.UserId == agent.UserId && a.AgentId != agent.AgentId))
                return Task.FromException(new EntityAlreadyExistsException("agent", "user_id"));

            // Store-owned stamp, as the Postgres store's INSERT and UPDATE write it: a first save carries the creation
            // time, a save that changes the stored state the write time, and any other save keeps the stored stamp
            // whatever the caller set.
            var key = (agent.TenantId, agent.AgentId);
            agent.StateChangedAt = _savedStates.TryGetValue(key, out var saved)
                ? saved.State != agent.State ? _time.GetUtcNow() : saved.ChangedAt
                : agent.CreatedAt;
            _savedStates[key] = (agent.State, agent.StateChangedAt);
            _items[key] = agent;
        }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(TenantId tenantId, EntityId agentId, CancellationToken ct)
    {
        lock (_writeLock)
        {
            _items.TryRemove((tenantId, agentId), out _);
            _savedStates.Remove((tenantId, agentId));
        }
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<Agent> StreamRoutableAgentsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var agent in _items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (AgentStateMachine.IsRoutable(agent.State))
                yield return agent;
        }
        await Task.CompletedTask;
    }

    public async IAsyncEnumerable<Agent> StreamPendingPauseAgentsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var agent in _items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (agent.HasPendingPause)
                yield return agent;
        }
        await Task.CompletedTask;
    }

    public async IAsyncEnumerable<Agent> StreamOfflineAgentsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var agent in _items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (agent.State == AgentState.Offline)
                yield return agent;
        }
        await Task.CompletedTask;
    }
}
