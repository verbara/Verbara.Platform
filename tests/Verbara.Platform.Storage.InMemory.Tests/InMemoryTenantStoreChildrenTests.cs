using FluentAssertions.Execution;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary>
/// A tenant moves to <c>Deleted</c> only when every direct child of it is <c>Deleted</c>. The Postgres store is held to
/// the same cases by <c>PostgresTenantStoreChildrenTests</c>.
/// </summary>
public sealed class InMemoryTenantStoreChildrenTests
{
    private const string Parent = "parent";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly InMemoryTenantStore _store = new();

    [Theory]
    [InlineData(TenantStatus.Active)]
    [InlineData(TenantStatus.Warning)]
    [InlineData(TenantStatus.Degraded)]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.PendingDeletion)]
    public async Task UpdateStatusAsync_ShouldThrowAndKeepTheParent_WhenAChildIsNotDeleted(TenantStatus child)
    {
        await _store.UpsertAsync(Row(Parent, TenantStatus.Active, parent: null));
        await _store.UpsertAsync(Row("child", child, Parent));

        var thrown = await Record.ExceptionAsync(() => _store.UpdateStatusAsync(Parent, TenantStatus.Deleted).AsTask());

        using var scope = new AssertionScope();
        var refusal = thrown is PlatformException refused ? refused.Code : $"not a PlatformException: {thrown?.GetType().Name ?? "nothing"}";
        refusal.Should().Be("tenant-has-children");
        (await _store.GetAsync(Parent)).Should().BeEquivalentTo(Row(Parent, TenantStatus.Active, parent: null));
        (await _store.GetAsync("child")).Should().BeEquivalentTo(Row("child", child, Parent));
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldDeleteTheParent_WhenItsChildIsDeleted()
    {
        await _store.UpsertAsync(Row(Parent, TenantStatus.Active, parent: null));
        await _store.UpsertAsync(Row("child", TenantStatus.Deleted, Parent));

        await _store.UpdateStatusAsync(Parent, TenantStatus.Deleted);

        (await _store.GetAsync(Parent))!.Status.Should().Be(TenantStatus.Deleted);
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldDeleteTheTenant_WhenItHasNoChild()
    {
        await _store.UpsertAsync(Row(Parent, TenantStatus.Active, parent: null));

        await _store.UpdateStatusAsync(Parent, TenantStatus.Deleted);

        (await _store.GetAsync(Parent))!.Status.Should().Be(TenantStatus.Deleted);
    }

    [Fact]
    public async Task UpdateStatusAsync_ShouldDeleteTheTenant_WhenTheChildBelongsToAnotherParent()
    {
        await _store.UpsertAsync(Row(Parent, TenantStatus.Active, parent: null));
        await _store.UpsertAsync(Row("other", TenantStatus.Active, parent: null));
        await _store.UpsertAsync(Row("child", TenantStatus.Active, "other"));

        await _store.UpdateStatusAsync(Parent, TenantStatus.Deleted);

        (await _store.GetAsync(Parent))!.Status.Should().Be(TenantStatus.Deleted);
    }

    /// <summary>A new instance each time: the store keeps the one it is given and moves its status in place.</summary>
    private static Tenant Row(string id, TenantStatus status, string? parent) => new()
    {
        TenantId = id,
        Name = id,
        Status = status,
        Type = parent is null ? TenantType.Partner : TenantType.Customer,
        ParentTenantId = parent,
        CreatedAt = T0,
        UpdatedAt = T0,
    };
}
