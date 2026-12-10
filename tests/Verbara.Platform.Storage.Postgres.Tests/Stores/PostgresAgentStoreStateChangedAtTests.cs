using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.Postgres.Stores;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// supervisors-read-the-agent-roster (design D3, spec "Platform SHALL record when an agent's state last changed"):
/// <c>state_changed_at</c> is stamped by the store, in the <c>UPDATE</c> itself, when the stored state changes, and only
/// then. Runs on the real embedded migrations, on Postgres 18 pinned by digest (the construct of D3 was measured on
/// Postgres 18 by cell PLT-ROS-03). Each test uses a tenant of its own, so the shared container needs no reset.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresAgentStoreStateChangedAtTests : IClassFixture<PinnedPostgres18MigrationsFixture>
{
    // Far from the test run, so a stamp written by the database's now() can never equal it.
    private static readonly DateTimeOffset CreatedAt = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly PinnedPostgres18MigrationsFixture _fixture;
    private readonly PostgresAgentStore _sut;
    private readonly TenantId _tenant = new($"ros-{Guid.NewGuid():N}");

    public PostgresAgentStoreStateChangedAtTests(PinnedPostgres18MigrationsFixture fixture)
    {
        _fixture = fixture;
        _sut = new PostgresAgentStore(fixture.DataSource);
    }

    private async Task<Agent> InsertAgentAsync(AgentState state)
    {
        var agent = new Agent
        {
            AgentId = EntityId.New(),
            TenantId = _tenant,
            UserId = EntityId.New(),
            DisplayName = "Ana Ruiz",
            State = state,
            CreatedAt = CreatedAt,
        };
        await AgentInsert.InsertAsync(_fixture.DataSource, agent);
        return agent;
    }

    private async Task<Agent> LoadAsync(EntityId agentId) =>
        (await _sut.GetByIdAsync(_tenant, agentId, CancellationToken.None))!;

    /// <summary>A row as an older release left it: the column added by migration 039 holds null.</summary>
    private async Task ClearStampAsync(EntityId agentId)
    {
        await using var cmd = _fixture.DataSource.CreateCommand(
            "UPDATE agents SET state_changed_at = NULL WHERE tenant_id = @TenantId AND agent_id = @AgentId");
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = _tenant.Value });
        cmd.Parameters.Add(new NpgsqlParameter("AgentId", NpgsqlDbType.Text) { Value = agentId.Value });
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task InsertAsync_ShouldStampStateChangedAtWithTheCreationTime_WhenAnAgentIsCreated()
    {
        var agent = await InsertAgentAsync(AgentState.Offline);

        (await LoadAsync(agent.AgentId)).StateChangedAt.Should().Be(CreatedAt);
    }

    [Fact]
    public async Task SaveAsync_ShouldStampStateChangedAtWithTheWriteTime_WhenTheStateChanges()
    {
        var agent = await InsertAgentAsync(AgentState.Available);
        var loaded = await LoadAsync(agent.AgentId);
        var before = DateTimeOffset.UtcNow;

        loaded.State = AgentState.Break;
        await _sut.SaveAsync(loaded, CancellationToken.None);

        var stamped = (await LoadAsync(agent.AgentId)).StateChangedAt;
        stamped.Should().NotBeNull();
        stamped!.Value.Should().BeCloseTo(before, TimeSpan.FromMinutes(1));
        stamped.Value.Should().BeAfter(CreatedAt);
    }

    [Fact]
    public async Task SaveAsync_ShouldKeepStateChangedAt_WhenOnlyTheDisplayNameChanges()
    {
        var agent = await InsertAgentAsync(AgentState.Available);
        var loaded = await LoadAsync(agent.AgentId);

        loaded.DisplayName = "Ana Ruiz Paz";
        await _sut.SaveAsync(loaded, CancellationToken.None);

        var reloaded = await LoadAsync(agent.AgentId);
        reloaded.DisplayName.Should().Be("Ana Ruiz Paz");
        reloaded.StateChangedAt.Should().Be(CreatedAt);
    }

    [Fact]
    public async Task SaveAsync_ShouldIgnoreTheCallersStateChangedAt_WhenTheStateIsKept()
    {
        var agent = await InsertAgentAsync(AgentState.Available);
        var loaded = await LoadAsync(agent.AgentId);

        // Store-owned: a value the caller set is never written.
        loaded.StateChangedAt = new DateTimeOffset(2030, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await _sut.SaveAsync(loaded, CancellationToken.None);

        (await LoadAsync(agent.AgentId)).StateChangedAt.Should().Be(CreatedAt);
    }

    [Fact]
    public async Task SaveAsync_ShouldStampAgainstTheStoredState_WhenTheCallerHoldsAStaleEntity()
    {
        var agent = await InsertAgentAsync(AgentState.Available);
        var stale = await LoadAsync(agent.AgentId);
        var fresh = await LoadAsync(agent.AgentId);
        fresh.State = AgentState.Break;
        await _sut.SaveAsync(fresh, CancellationToken.None);
        var firstStamp = (await LoadAsync(agent.AgentId)).StateChangedAt;

        // The stale copy still says Available and writes it back: the stored state changes (Break -> Available), so
        // the store stamps, whatever the caller loaded.
        stale.DisplayName = "Ana";
        await _sut.SaveAsync(stale, CancellationToken.None);

        var reloaded = await LoadAsync(agent.AgentId);
        firstStamp.Should().NotBeNull().And.NotBe(CreatedAt);
        reloaded.State.Should().Be(AgentState.Available);
        reloaded.StateChangedAt.Should().NotBeNull();
        reloaded.StateChangedAt!.Value.Should().BeOnOrAfter(firstStamp!.Value);
    }

    [Fact]
    public async Task SaveAsync_ShouldKeepStateChangedAtNull_WhenAMigratedRowIsSavedWithItsState()
    {
        var agent = await InsertAgentAsync(AgentState.Available);
        await ClearStampAsync(agent.AgentId);
        var loaded = await LoadAsync(agent.AgentId);

        loaded.DisplayName = "Ana R.";
        await _sut.SaveAsync(loaded, CancellationToken.None);

        (await LoadAsync(agent.AgentId)).StateChangedAt.Should().BeNull();
    }

    [Fact]
    public async Task SaveAsync_ShouldStampAMigratedRow_WhenItsStateFirstChanges()
    {
        var agent = await InsertAgentAsync(AgentState.Available);
        await ClearStampAsync(agent.AgentId);
        var loaded = await LoadAsync(agent.AgentId);
        var before = DateTimeOffset.UtcNow;

        loaded.State = AgentState.Break;
        await _sut.SaveAsync(loaded, CancellationToken.None);

        var stamped = (await LoadAsync(agent.AgentId)).StateChangedAt;
        stamped.Should().NotBeNull();
        stamped!.Value.Should().BeCloseTo(before, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task EveryRead_ShouldCarryStateChangedAt_WhenAgentsAreReadAnyWay()
    {
        var agent = await InsertAgentAsync(AgentState.Offline);

        var listed = await _sut.ListAsync(_tenant, new AgentQuery { Page = 1, PageSize = 10 }, CancellationToken.None);
        var keyset = await _sut.ListPageAfterAsync(_tenant, null, 10, CancellationToken.None);
        var byIds = await _sut.GetByIdsAsync(_tenant, [agent.AgentId], CancellationToken.None);
        var byUser = await _sut.GetByUserIdAsync(_tenant, agent.UserId, CancellationToken.None);
        var streamed = new List<Agent>();
        await foreach (var offline in _sut.StreamOfflineAgentsAsync(CancellationToken.None))
            if (offline.TenantId == _tenant && offline.AgentId == agent.AgentId)
                streamed.Add(offline);

        listed.Items.Should().ContainSingle().Which.StateChangedAt.Should().Be(CreatedAt);
        keyset.Should().ContainSingle().Which.StateChangedAt.Should().Be(CreatedAt);
        byIds.Should().ContainSingle().Which.StateChangedAt.Should().Be(CreatedAt);
        byUser!.StateChangedAt.Should().Be(CreatedAt);
        streamed.Should().ContainSingle().Which.StateChangedAt.Should().Be(CreatedAt);
    }
}
