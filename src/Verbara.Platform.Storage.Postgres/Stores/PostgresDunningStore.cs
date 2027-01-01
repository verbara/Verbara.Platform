using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Billing;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Stores;

internal sealed class PostgresDunningStore : IDunningStore
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly Func<Task>? _beforePauseCommitted;

    public PostgresDunningStore(NpgsqlDataSource dataSource)
        : this(dataSource, beforePauseCommitted: null)
    {
    }

    /// <summary>For tests: <paramref name="beforePauseCommitted"/> runs while <see cref="SetPausedAsync"/> holds what it wrote.</summary>
    internal PostgresDunningStore(NpgsqlDataSource dataSource, Func<Task>? beforePauseCommitted)
    {
        _dataSource = dataSource;
        _beforePauseCommitted = beforePauseCommitted;
    }

    private const string SelectColumns =
        "dunning_id, tenant_id, invoice_id, current_stage, started_at, " +
        "escalated_at, resolved_at, is_paused, is_active";

    // Run by PostgresTenantBillingSettlementWriter inside its transaction.
    internal const string CloseActiveSql =
        "UPDATE dunning_records SET is_active = FALSE, resolved_at = @ResolvedAt, updated_at = NOW() " +
        "WHERE tenant_id = @TenantId AND is_active = TRUE RETURNING dunning_id, invoice_id, current_stage";

    // The conflict branch leaves out is_paused: only SetPausedAsync changes a stored flag, so a write from a copy read before
    // a pause keeps the pause. An insert stores the flag it is given. A closed record stays as it is, whatever an earlier
    // read of it is written with. Measured on PostgreSQL 16 and 18 by verbara-lab PLT-TLC-02 (this exact text).
    internal const string UpsertSql =
        "INSERT INTO dunning_records " +
        "(dunning_id, tenant_id, invoice_id, current_stage, started_at, escalated_at, resolved_at, is_paused, is_active, created_at, updated_at) " +
        "VALUES (@DunningId, @TenantId, @InvoiceId, @CurrentStage, @StartedAt, @EscalatedAt, @ResolvedAt, @IsPaused, @IsActive, NOW(), NOW()) " +
        "ON CONFLICT (dunning_id) DO UPDATE SET " +
        "  current_stage = EXCLUDED.current_stage, " +
        "  escalated_at  = EXCLUDED.escalated_at, " +
        "  resolved_at   = EXCLUDED.resolved_at, " +
        "  is_active     = EXCLUDED.is_active, " +
        "  updated_at    = NOW() " +
        "WHERE dunning_records.is_active";

    internal static void AddUpsertParameters(NpgsqlParameterCollection p, DunningRecord record)
    {
        p.Add(new NpgsqlParameter("DunningId",    record.DunningId));
        p.Add(new NpgsqlParameter("TenantId",     record.TenantId));
        p.Add(new NpgsqlParameter("InvoiceId",    record.InvoiceId));
        p.Add(new NpgsqlParameter("CurrentStage", record.CurrentStage.ToString()));
        p.Add(new NpgsqlParameter("StartedAt",    record.StartedAt.UtcDateTime));
        p.Add(new NpgsqlParameter("EscalatedAt", NpgsqlDbType.TimestampTz) { Value = (object?)record.EscalatedAt?.UtcDateTime ?? DBNull.Value });
        p.Add(new NpgsqlParameter("ResolvedAt", NpgsqlDbType.TimestampTz) { Value = (object?)record.ResolvedAt?.UtcDateTime ?? DBNull.Value });
        p.Add(new NpgsqlParameter("IsPaused",     record.IsPaused));
        p.Add(new NpgsqlParameter("IsActive",     record.IsActive));
    }

    public async Task<DunningRecord?> GetActiveAsync(string tenantId, CancellationToken ct = default)
    {
        // One active record per overdue invoice, so there may be several.
        var row = await _dataSource.QueryFirstOrDefaultAsync(
            $"SELECT {SelectColumns} FROM dunning_records WHERE tenant_id = @TenantId AND is_active = TRUE " +
            "ORDER BY is_paused, started_at, dunning_id COLLATE \"C\" LIMIT 1",
            p => p.Add(new NpgsqlParameter("TenantId", tenantId)),
            DunningRecordRow.Map, ct);

        return row?.ToModel();
    }

    public async Task<DunningRecord?> GetByInvoiceAsync(string invoiceId, CancellationToken ct = default)
    {
        var row = await _dataSource.QuerySingleOrDefaultAsync(
            $"SELECT {SelectColumns} FROM dunning_records WHERE invoice_id = @InvoiceId",
            p => p.Add(new NpgsqlParameter("InvoiceId", invoiceId)),
            DunningRecordRow.Map, ct);

        return row?.ToModel();
    }

    public async Task<IReadOnlyList<DunningRecord>> ListActiveAsync(CancellationToken ct = default)
    {
        var rows = await _dataSource.QueryListAsync(
            $"SELECT {SelectColumns} FROM dunning_records WHERE is_active = TRUE",
            p => { },
            DunningRecordRow.Map, ct);

        return rows.Select(r => r.ToModel()).ToList();
    }

    public async Task UpsertAsync(DunningRecord record, CancellationToken ct = default) =>
        await _dataSource.ExecuteAsync(UpsertSql, p => AddUpsertParameters(p, record), ct);

    public async Task<IReadOnlyList<DunningPauseChange>> SetPausedAsync(
        string tenantId, bool isPaused, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The tenant's row first, as every writer of its dunning records: one common first lock leaves no cycle, so this
        // transaction may hold several records while a delete's CloseActiveSql waits for it. With no tenant stored there is
        // no lock, and the records of that id are still paused or resumed.
        await PostgresTenantStore.LockForDunningAsync(conn, tx, tenantId, ct).ConfigureAwait(false);

        var changes = new List<DunningPauseChange>();
        foreach (var id in await ListActiveIdsAsync(conn, tx, tenantId, ct).ConfigureAwait(false))
        {
            var change = await SetPausedOneAsync(conn, tx, id, isPaused, ct).ConfigureAwait(false);
            if (change is not null)
                changes.Add(change);
        }

        if (_beforePauseCommitted is not null)
            await _beforePauseCommitted().ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return changes;
    }

    /// <summary>The tenant's active records as <paramref name="tx"/> sees them, for a unit that holds the tenant's row.</summary>
    internal static async Task<List<DunningRecord>> ListActiveAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, CancellationToken ct)
    {
        var records = new List<DunningRecord>();
        await using var cmd = new NpgsqlCommand(
            $"SELECT {SelectColumns} FROM dunning_records WHERE tenant_id = @TenantId AND is_active = TRUE " +
            "ORDER BY started_at, dunning_id COLLATE \"C\"",
            conn,
            tx);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", tenantId));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = DunningRecordRow.Map(reader);
            // Not the ArgumentException of Enum.Parse in ToModel, which would blame a payment's request (400) for a bad
            // stored row.
            if (!Enum.TryParse<TenantStatus>(row.current_stage, out _))
                throw new InvalidDataException($"Dunning record '{row.dunning_id}' has an unknown current_stage.");
            records.Add(row.ToModel());
        }

        return records;
    }

    // Both use NpgsqlCommand because the NpgsqlExecutor facade offers no query on a connection.
    private static async Task<List<string>> ListActiveIdsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, CancellationToken ct)
    {
        var ids = new List<string>();
        await using var cmd = new NpgsqlCommand(
            "SELECT dunning_id FROM dunning_records WHERE tenant_id = @TenantId AND is_active = TRUE " +
            "ORDER BY started_at, dunning_id COLLATE \"C\"",
            conn,
            tx);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", tenantId));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            ids.Add(reader.GetString("dunning_id"));
        return ids;
    }

    // Null when the record was closed meanwhile.
    private static async Task<DunningPauseChange?> SetPausedOneAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string dunningId, bool isPaused, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "WITH open_record AS (" +
            "  SELECT dunning_id AS open_id, is_paused AS was_paused FROM dunning_records " +
            "  WHERE dunning_id = @DunningId AND is_active = TRUE FOR UPDATE) " +
            "UPDATE dunning_records SET is_paused = @IsPaused, updated_at = NOW() FROM open_record " +
            $"WHERE dunning_id = open_id RETURNING {SelectColumns}, was_paused",
            conn,
            tx);
        cmd.Parameters.Add(new NpgsqlParameter("DunningId", dunningId));
        cmd.Parameters.Add(new NpgsqlParameter("IsPaused", isPaused));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new DunningPauseChange(DunningRecordRow.Map(reader).ToModel(), reader.GetBoolean("was_paused"))
            : null;
    }

    private sealed class DunningRecordRow
    {
        public string dunning_id { get; init; } = null!;
        public string tenant_id { get; init; } = null!;
        public string invoice_id { get; init; } = null!;
        public string current_stage { get; init; } = null!;
        public DateTime started_at { get; init; }
        public DateTime? escalated_at { get; init; }
        public DateTime? resolved_at { get; init; }
        public bool is_paused { get; init; }
        public bool is_active { get; init; }

        public static DunningRecordRow Map(NpgsqlDataReader r) => new()
        {
            dunning_id    = r.GetString("dunning_id"),
            tenant_id     = r.GetString("tenant_id"),
            invoice_id    = r.GetString("invoice_id"),
            current_stage = r.GetString("current_stage"),
            started_at    = r.GetDateTime("started_at"),
            escalated_at  = r.GetDateTimeOrNull("escalated_at"),
            resolved_at   = r.GetDateTimeOrNull("resolved_at"),
            is_paused     = r.GetBoolean("is_paused"),
            is_active     = r.GetBoolean("is_active"),
        };

        public DunningRecord ToModel() => new()
        {
            DunningId    = dunning_id,
            TenantId     = tenant_id,
            InvoiceId    = invoice_id,
            CurrentStage = Enum.Parse<TenantStatus>(current_stage),
            StartedAt    = new DateTimeOffset(started_at, TimeSpan.Zero),
            EscalatedAt  = escalated_at.HasValue ? new DateTimeOffset(escalated_at.Value, TimeSpan.Zero) : null,
            ResolvedAt   = resolved_at.HasValue ? new DateTimeOffset(resolved_at.Value, TimeSpan.Zero) : null,
            IsPaused     = is_paused,
            IsActive     = is_active,
        };
    }
}
