using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary>
/// deleted-tenant-stays-deleted (design D3, task 2.1): the store keeps a stored <c>Deleted</c> status whatever a
/// writer sends, and still writes the other columns. The cells of PLT-TLC-01 (G1 to G6) on the in-memory store.
/// </summary>
public sealed class InMemoryTenantStoreDeletedGuardTests
{
    private static readonly DateTimeOffset Old = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset New = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static Tenant Row(string id, string name, TenantStatus status, DateTimeOffset at, string option) => new()
    {
        TenantId = id,
        Name = name,
        Status = status,
        Type = TenantType.Customer,
        ParentTenantId = "platform",
        Options = new TenantOptions { MaxConcurrentChannels = option == "old" ? 1 : 2 },
        Metadata = new Dictionary<string, string> { ["m"] = option },
        CreatedAt = at,
        UpdatedAt = at,
    };

    private static async Task<InMemoryTenantStore> SeededAsync(string id, TenantStatus status)
    {
        var store = new InMemoryTenantStore();
        await store.UpsertAsync(Row(id, "old-name", TenantStatus.Active, Old, "old"));
        if (status != TenantStatus.Active)
            await store.UpdateStatusAsync(id, status);
        return store;
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldKeepDeleted_WhenADeletedTenantIsActivated()
    {
        var store = await SeededAsync("g1", TenantStatus.Deleted);
        var deletedAt = (await store.GetAsync("g1"))!.UpdatedAt;

        await store.UpdateStatusAsync("g1", TenantStatus.Active);

        var stored = (await store.GetAsync("g1"))!;
        stored.Status.Should().Be(TenantStatus.Deleted);
        stored.UpdatedAt.Should().Be(deletedAt, "a refused move writes nothing");
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldMove_WhenTheTenantIsActive()
    {
        var store = await SeededAsync("g2", TenantStatus.Active);

        await store.UpdateStatusAsync("g2", TenantStatus.Suspended);

        (await store.GetAsync("g2"))!.Status.Should().Be(TenantStatus.Suspended);
    }

    [Fact]
    public async Task UpsertAsync_ShouldKeepDeletedAndWriteTheOtherColumns_WhenADeletedTenantIsUpsertedActive()
    {
        var store = await SeededAsync("g3", TenantStatus.Deleted);

        await store.UpsertAsync(Row("g3", "new-name", TenantStatus.Active, New, "new"));

        var stored = (await store.GetAsync("g3"))!;
        stored.Status.Should().Be(TenantStatus.Deleted);
        stored.Name.Should().Be("new-name");
        stored.Options.MaxConcurrentChannels.Should().Be(2);
        stored.Metadata.Should().Contain("m", "new");
        stored.UpdatedAt.Should().Be(New);
    }

    [Fact]
    public async Task UpsertAsync_ShouldMove_WhenTheTenantIsActive()
    {
        var store = await SeededAsync("g4", TenantStatus.Active);

        await store.UpsertAsync(Row("g4", "new-name", TenantStatus.Suspended, New, "new"));

        var stored = (await store.GetAsync("g4"))!;
        stored.Status.Should().Be(TenantStatus.Suspended);
        stored.Name.Should().Be("new-name");
    }

    [Fact]
    public async Task UpsertAsync_ShouldKeepDeleted_WhenARenameReadTheTenantBeforeItWasDeleted()
    {
        var store = await SeededAsync("g5", TenantStatus.Active);
        var read = (await store.GetAsync("g5"))!.Status;

        await store.UpdateStatusAsync("g5", TenantStatus.Deleted);
        await store.UpsertAsync(Row("g5", "new-name", read, New, "new"));

        var stored = (await store.GetAsync("g5"))!;
        read.Should().Be(TenantStatus.Active);
        stored.Status.Should().Be(TenantStatus.Deleted);
        stored.Name.Should().Be("new-name");
    }

    [Fact]
    public async Task UpsertAsync_ShouldInsert_WhenTheIdIsNew()
    {
        var store = new InMemoryTenantStore();

        await store.UpsertAsync(Row("g6", "new-name", TenantStatus.Active, New, "new"));

        (await store.GetAsync("g6"))!.Status.Should().Be(TenantStatus.Active);
    }
}
