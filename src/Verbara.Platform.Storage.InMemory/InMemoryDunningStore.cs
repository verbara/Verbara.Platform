using System.Collections.Concurrent;
using Verbara.Platform.Billing;

namespace Verbara.Platform.Storage.InMemory;

internal sealed class InMemoryDunningStore : IDunningStore
{
    // As InMemoryInvoiceStore: the store's own copies, replaced by a write and copied by a read.
    private readonly ConcurrentDictionary<string, DunningRecord> _store = new();

    /// <summary>
    /// Held by everything that writes a tenant's records together with something else, as the tenant's row is on Postgres.
    /// A semaphore and not a <see cref="Lock"/>, because a holder may await. It is not re-entrant: whoever holds it must
    /// not call <see cref="SetPausedAsync"/>. It is one gate for every tenant, which is enough for development and tests.
    /// </summary>
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    public Task<DunningRecord?> GetActiveAsync(string tenantId, CancellationToken ct = default) =>
        Task.FromResult(CopyOrNull(_store.Values
            .Where(r => r.TenantId == tenantId && r.IsActive)
            .OrderBy(r => r.IsPaused).ThenBy(r => r.StartedAt).ThenBy(r => r.DunningId, StringComparer.Ordinal)
            .FirstOrDefault()));

    public Task<DunningRecord?> GetByInvoiceAsync(string invoiceId, CancellationToken ct = default) =>
        Task.FromResult(CopyOrNull(_store.Values.FirstOrDefault(r => r.InvoiceId == invoiceId)));

    public Task<IReadOnlyList<DunningRecord>> ListActiveAsync(CancellationToken ct = default)
    {
        var result = _store.Values.Where(r => r.IsActive).Select(Copy).ToList();
        return Task.FromResult<IReadOnlyList<DunningRecord>>(result);
    }

    public Task UpsertAsync(DunningRecord record, CancellationToken ct = default)
    {
        var copy = Copy(record);
        // As PostgresDunningStore's conflict branch: a closed record stays as it is, and an open one keeps its pause flag.
        _store.AddOrUpdate(record.DunningId, copy, (_, stored) =>
        {
            if (!stored.IsActive)
                return stored;
            var written = Copy(copy);
            written.IsPaused = stored.IsPaused;
            return written;
        });
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<DunningPauseChange>> SetPausedAsync(
        string tenantId, bool isPaused, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return SetPaused(tenantId, isPaused);
        }
        finally
        {
            Gate.Release();
        }
    }

    private List<DunningPauseChange> SetPaused(string tenantId, bool isPaused)
    {
        var changes = new List<DunningPauseChange>();
        foreach (var id in _store.Values.Where(r => r.TenantId == tenantId).Select(r => r.DunningId))
        {
            while (_store.TryGetValue(id, out var stored) && stored.IsActive)
            {
                var after = Copy(stored);
                after.IsPaused = isPaused;
                if (!_store.TryUpdate(id, after, stored))
                    continue;
                changes.Add(new DunningPauseChange(Copy(after), stored.IsPaused));
                break;
            }
        }

        return [.. changes.OrderBy(c => c.Record.StartedAt).ThenBy(c => c.Record.DunningId, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Closes every active record of <paramref name="tenantId"/> at <paramref name="resolvedAt"/>, as
    /// <c>PostgresDunningStore.CloseActiveSql</c>; each is returned as it was and as it is now.
    /// </summary>
    internal IReadOnlyList<(DunningRecord Before, DunningRecord After)> CloseActive(string tenantId, DateTimeOffset resolvedAt)
    {
        var closed = new List<(DunningRecord, DunningRecord)>();
        foreach (var id in _store.Values.Where(r => r.TenantId == tenantId).Select(r => r.DunningId))
        {
            while (_store.TryGetValue(id, out var stored) && stored.IsActive)
            {
                var after = Copy(stored);
                after.IsActive = false;
                after.ResolvedAt = resolvedAt;
                if (_store.TryUpdate(id, after, stored))
                    closed.Add((stored, after));
            }
        }

        return closed;
    }

    /// <summary>The active records of <paramref name="tenantId"/>.</summary>
    internal IReadOnlyList<DunningRecord> ListActive(string tenantId) =>
        [.. _store.Values.Where(r => r.TenantId == tenantId && r.IsActive).Select(Copy)];

    /// <summary>Changes one record while it is active, and returns it as it was; null when it is not stored or is closed.</summary>
    internal DunningRecord? ChangeActive(string dunningId, Action<DunningRecord> change)
    {
        while (_store.TryGetValue(dunningId, out var stored) && stored.IsActive)
        {
            var after = Copy(stored);
            change(after);
            if (_store.TryUpdate(dunningId, after, stored))
                return stored;
        }

        return null;
    }

    /// <summary>
    /// Puts back a record <see cref="CloseActive"/> or <see cref="ChangeActive"/> wrote in a unit that then failed. It
    /// bypasses the closed-record guard because that write never became the stored state.
    /// </summary>
    internal void Restore(DunningRecord before) => _store[before.DunningId] = before;

    /// <summary>Takes out a record that was opened in a unit that then failed.</summary>
    internal void Remove(string dunningId) => _store.TryRemove(dunningId, out _);

    private static DunningRecord? CopyOrNull(DunningRecord? record) => record is null ? null : Copy(record);

    private static DunningRecord Copy(DunningRecord record) => new()
    {
        DunningId = record.DunningId,
        TenantId = record.TenantId,
        InvoiceId = record.InvoiceId,
        CurrentStage = record.CurrentStage,
        StartedAt = record.StartedAt,
        EscalatedAt = record.EscalatedAt,
        ResolvedAt = record.ResolvedAt,
        IsPaused = record.IsPaused,
        IsActive = record.IsActive,
    };
}
