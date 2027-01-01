using FluentAssertions.Execution;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Sdk.Pro.MultiTenant;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// A tenant moves to <c>Deleted</c> only when every direct child of it is <c>Deleted</c>, and the upgrade note's query
/// lists the children that already have a deleted parent. On the pinned PostgreSQL 18; the class shares one database,
/// so each case asserts on its own tenant ids only. The in-memory store is held to the same cases by
/// <c>InMemoryTenantStoreChildrenTests</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresTenantStoreChildrenTests(PinnedPostgres18MigrationsFixture fixture, ITestOutputHelper output)
    : IClassFixture<PinnedPostgres18MigrationsFixture>
{
    /// <summary>The upgrade note's query, held to the CHANGELOG by <see cref="DeletedParentUpgradeNoteTests"/>.</summary>
    internal const string UpgradeNoteQuery = """
        SELECT p.tenant_id AS deleted_parent, c.tenant_id AS child, c.status
        FROM tenants c
        JOIN tenants p ON p.tenant_id = c.parent_tenant_id
        WHERE p.status = 2 AND c.status <> 2
        ORDER BY p.tenant_id, c.tenant_id;
        """;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly PostgresTenantStore _store = new(fixture.DataSource);

    [Theory]
    [InlineData(TenantStatus.Active)]
    [InlineData(TenantStatus.Warning)]
    [InlineData(TenantStatus.Degraded)]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.PendingDeletion)]
    public async Task UpdateStatusAsync_ShouldThrowAndKeepTheParent_WhenAChildIsNotDeleted(TenantStatus child)
    {
        var parentId = await SeedAsync(TenantStatus.Active);
        var childId = await SeedAsync(child, parentId);
        var parentBefore = await _store.GetAsync(parentId);
        var childBefore = await _store.GetAsync(childId);

        var thrown = await Record.ExceptionAsync(() => _store.UpdateStatusAsync(parentId, TenantStatus.Deleted).AsTask());

        using var scope = new AssertionScope();
        var refusal = thrown is PlatformException refused ? refused.Code : $"not a PlatformException: {thrown?.GetType().Name ?? "nothing"}";
        refusal.Should().Be("tenant-has-children");
        parentBefore!.Status.Should().Be(TenantStatus.Active);
        (await _store.GetAsync(parentId)).Should().BeEquivalentTo(parentBefore);
        (await _store.GetAsync(childId)).Should().BeEquivalentTo(childBefore);
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldDeleteTheParent_WhenItsChildIsDeleted()
    {
        var parentId = await SeedAsync(TenantStatus.Active);
        await SeedAsync(TenantStatus.Deleted, parentId);

        await _store.UpdateStatusAsync(parentId, TenantStatus.Deleted);

        (await _store.GetAsync(parentId))!.Status.Should().Be(TenantStatus.Deleted);
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldDeleteTheTenant_WhenItHasNoChild()
    {
        var parentId = await SeedAsync(TenantStatus.Active);

        await _store.UpdateStatusAsync(parentId, TenantStatus.Deleted);

        (await _store.GetAsync(parentId))!.Status.Should().Be(TenantStatus.Deleted);
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldDeleteTheTenant_WhenTheChildBelongsToAnotherParent()
    {
        var parentId = await SeedAsync(TenantStatus.Active);
        await SeedAsync(TenantStatus.Active, await SeedAsync(TenantStatus.Active));

        await _store.UpdateStatusAsync(parentId, TenantStatus.Deleted);

        (await _store.GetAsync(parentId))!.Status.Should().Be(TenantStatus.Deleted);
    }

    [Fact]
    public async Task UpgradeNoteQuery_ShouldListOnlyTheChildThatIsNotDeleted_WhenItsParentIsDeleted()
    {
        var deletedParent = await SeedAsync(TenantStatus.Deleted);
        var suspendedChild = await SeedAsync(TenantStatus.Suspended, deletedParent);
        var deletedChild = await SeedAsync(TenantStatus.Deleted, deletedParent);
        var liveParent = await SeedAsync(TenantStatus.Active);
        var liveChild = await SeedAsync(TenantStatus.Active, liveParent);
        var own = new[] { deletedParent, suspendedChild, deletedChild, liveParent, liveChild };

        var listed = (await RunUpgradeNoteQueryAsync()).Where(r => own.Contains(r.Parent) || own.Contains(r.Child));

        listed.Should().Equal((deletedParent, suspendedChild, (int)TenantStatus.Suspended));
    }

    private async Task<List<(string Parent, string Child, int Status)>> RunUpgradeNoteQueryAsync()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SET TRANSACTION READ ONLY";
        await command.ExecuteNonQueryAsync();

        command.CommandText = UpgradeNoteQuery;
        var rows = new List<(string Parent, string Child, int Status)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        rows.ForEach(row => output.WriteLine(row.ToString()));
        return rows;
    }

    private async Task<string> SeedAsync(TenantStatus status, string? parent = null)
    {
        var id = $"children-{Guid.NewGuid():N}";
        await _store.UpsertAsync(new Tenant
        {
            TenantId = id,
            Name = id,
            Status = status,
            Type = parent is null ? TenantType.Partner : TenantType.Customer,
            ParentTenantId = parent,
            CreatedAt = T0,
            UpdatedAt = T0,
        });
        return id;
    }
}
