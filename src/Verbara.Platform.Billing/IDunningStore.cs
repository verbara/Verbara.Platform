namespace Verbara.Platform.Billing;

public interface IDunningStore
{
    /// <summary>
    /// The tenant's leading active record, or null. A tenant has one active record per overdue invoice: an unpaused one
    /// leads a paused one, then the oldest start, then the id, so the answer is paused only when all of them are.
    /// </summary>
    Task<DunningRecord?> GetActiveAsync(string tenantId, CancellationToken ct = default);

    Task<DunningRecord?> GetByInvoiceAsync(string invoiceId, CancellationToken ct = default);
    Task<IReadOnlyList<DunningRecord>> ListActiveAsync(CancellationToken ct = default);

    /// <summary>
    /// Stores a new record as given. Over a stored one it writes the stage, the times and whether it is active, never the
    /// pause flag, which only <see cref="SetPausedAsync"/> changes; a closed record stays as it is.
    /// </summary>
    Task UpsertAsync(DunningRecord record, CancellationToken ct = default);

    /// <summary>
    /// Pauses or resumes every active record of the tenant, one write per record that touches only the flag and all of
    /// them together, and returns each as it is now with the flag it had, oldest start first, then by id. Empty when the
    /// tenant has no active record. It waits for any other write of the tenant's dunning, and the other way round.
    /// </summary>
    Task<IReadOnlyList<DunningPauseChange>> SetPausedAsync(string tenantId, bool isPaused, CancellationToken ct = default);
}
