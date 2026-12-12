using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// deleted-tenant-stays-deleted (design D3, task 2.1): <see cref="PostgresTenantStore"/> keeps a stored
/// <c>Deleted</c> status whatever a writer sends, and still writes the other columns. Repeats on the test substrate
/// (<c>postgres:16-alpine</c>, the real migrations) the cells G1 to G6 that verbara-lab PLT-TLC-01 measured on the
/// guarded SQL; each test uses a fresh tenant id.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresTenantStoreDeletedGuardTests : IClassFixture<MigrationsFixture>
{
    private static readonly DateTimeOffset Old = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset New = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly PostgresTenantStore _store;

    public PostgresTenantStoreDeletedGuardTests(MigrationsFixture fixture)
        => _store = new PostgresTenantStore(fixture.DataSource);

    private static string Fresh(string cell) => $"{cell}-{Guid.NewGuid():N}";

    private static Tenant Row(string id, string name, TenantStatus status, DateTimeOffset at, string option) => new()
    {
        TenantId = id,
        Name = name,
        Status = status,
        Type = TenantType.Customer,
        ParentTenantId = null,
        Options = new TenantOptions { MaxConcurrentChannels = option == "old" ? 1 : 2 },
        Metadata = new Dictionary<string, string> { ["m"] = option },
        CreatedAt = at,
        UpdatedAt = at,
    };

    private async Task<string> SeededAsync(string cell, TenantStatus status)
    {
        var id = Fresh(cell);
        await _store.UpsertAsync(Row(id, "old-name", TenantStatus.Active, Old, "old"));
        if (status != TenantStatus.Active)
            await _store.UpdateStatusAsync(id, status);
        return id;
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldKeepDeleted_WhenADeletedTenantIsActivated()
    {
        var id = await SeededAsync("g1", TenantStatus.Deleted);
        var deletedAt = (await _store.GetAsync(id))!.UpdatedAt;

        await _store.UpdateStatusAsync(id, TenantStatus.Active);

        var stored = (await _store.GetAsync(id))!;
        stored.Status.Should().Be(TenantStatus.Deleted);
        stored.UpdatedAt.Should().Be(deletedAt, "a refused move changes no row");
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldMove_WhenTheTenantIsActive()
    {
        var id = await SeededAsync("g2", TenantStatus.Active);

        await _store.UpdateStatusAsync(id, TenantStatus.Suspended);

        (await _store.GetAsync(id))!.Status.Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task UpsertAsync_ShouldKeepDeletedAndWriteTheOtherColumns_WhenADeletedTenantIsUpsertedActive()
    {
        var id = await SeededAsync("g3", TenantStatus.Deleted);

        await _store.UpsertAsync(Row(id, "new-name", TenantStatus.Active, New, "new"));

        var stored = (await _store.GetAsync(id))!;
        stored.Status.Should().Be(TenantStatus.Deleted);
        stored.Name.Should().Be("new-name");
        stored.Options.MaxConcurrentChannels.Should().Be(2);
        stored.Metadata.Should().Contain("m", "new");
        stored.UpdatedAt.Should().Be(New);
    }

    [Fact]
    public async Task UpsertAsync_ShouldMove_WhenTheTenantIsActive()
    {
        var id = await SeededAsync("g4", TenantStatus.Active);

        await _store.UpsertAsync(Row(id, "new-name", TenantStatus.Suspended, New, "new"));

        var stored = (await _store.GetAsync(id))!;
        stored.Status.Should().Be(TenantStatus.Suspended);
        stored.Name.Should().Be("new-name");
    }

    [Fact]
    public async Task UpsertAsync_ShouldKeepDeleted_WhenARenameReadTheTenantBeforeItWasDeleted()
    {
        var id = await SeededAsync("g5", TenantStatus.Active);
        var read = (await _store.GetAsync(id))!;

        await _store.UpdateStatusAsync(id, TenantStatus.Deleted);
        await _store.UpsertAsync(Row(id, "new-name", read.Status, New, "new"));

        var stored = (await _store.GetAsync(id))!;
        read.Status.Should().Be(TenantStatus.Active);
        stored.Status.Should().Be(TenantStatus.Deleted);
        stored.Name.Should().Be("new-name");
    }

    [Fact]
    public async Task UpsertAsync_ShouldInsert_WhenTheIdIsNew()
    {
        var id = Fresh("g6");

        await _store.UpsertAsync(Row(id, "new-name", TenantStatus.Active, New, "new"));

        (await _store.GetAsync(id))!.Status.Should().Be(TenantStatus.Active);
    }
}
