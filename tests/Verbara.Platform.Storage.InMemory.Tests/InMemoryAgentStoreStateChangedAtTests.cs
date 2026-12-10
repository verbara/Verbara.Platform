using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.InMemory;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary>
/// supervisors-read-the-agent-roster (design D3): the in-memory store stamps <see cref="Agent.StateChangedAt"/> as the
/// Postgres store does. It keeps the caller's instance, so it compares against the state it last saved, not against the
/// entity it is handed. The Postgres-only case (a row migrated with the column null) has no in-memory counterpart: an
/// in-memory agent is always created by a save.
/// </summary>
public sealed class InMemoryAgentStoreStateChangedAtTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly TenantId Tenant = new("tenant-ros");

    private static Agent NewAgent(AgentState state) => new()
    {
        AgentId = EntityId.New(),
        TenantId = Tenant,
        UserId = EntityId.New(),
        DisplayName = "Ana Ruiz",
        State = state,
        CreatedAt = CreatedAt,
    };

    private static async Task<Agent> LoadAsync(InMemoryAgentStore store, Agent agent) =>
        (await store.GetByIdAsync(Tenant, agent.AgentId, CancellationToken.None))!;

    [Fact]
    public async Task SaveAsync_ShouldStampStateChangedAtWithTheCreationTime_WhenAnAgentIsFirstSaved()
    {
        var store = new InMemoryAgentStore();
        var agent = NewAgent(AgentState.Offline);

        await store.SaveAsync(agent, CancellationToken.None);

        (await LoadAsync(store, agent)).StateChangedAt.Should().Be(CreatedAt);
    }

    [Fact]
    public async Task SaveAsync_ShouldStampStateChangedAtWithTheWriteTime_WhenTheStateChanges()
    {
        var store = new InMemoryAgentStore();
        var agent = NewAgent(AgentState.Available);
        await store.SaveAsync(agent, CancellationToken.None);
        var before = DateTimeOffset.UtcNow;

        // The same instance the store holds: the store must compare with the state it last saved.
        var loaded = await LoadAsync(store, agent);
        loaded.State = AgentState.Break;
        await store.SaveAsync(loaded, CancellationToken.None);
        var after = DateTimeOffset.UtcNow;

        var stamped = (await LoadAsync(store, agent)).StateChangedAt;
        stamped.Should().NotBeNull();
        stamped!.Value.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }

    [Fact]
    public async Task SaveAsync_ShouldKeepStateChangedAt_WhenOnlyTheDisplayNameChanges()
    {
        var store = new InMemoryAgentStore();
        var agent = NewAgent(AgentState.Available);
        await store.SaveAsync(agent, CancellationToken.None);

        var loaded = await LoadAsync(store, agent);
        loaded.DisplayName = "Ana Ruiz Paz";
        await store.SaveAsync(loaded, CancellationToken.None);

        (await LoadAsync(store, agent)).StateChangedAt.Should().Be(CreatedAt);
    }

    [Fact]
    public async Task SaveAsync_ShouldIgnoreTheCallersStateChangedAt_WhenTheStateIsKept()
    {
        var store = new InMemoryAgentStore();
        var agent = NewAgent(AgentState.Available);
        await store.SaveAsync(agent, CancellationToken.None);

        var loaded = await LoadAsync(store, agent);
        loaded.StateChangedAt = new DateTimeOffset(2030, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await store.SaveAsync(loaded, CancellationToken.None);

        (await LoadAsync(store, agent)).StateChangedAt.Should().Be(CreatedAt);
    }
}
