using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Pro.MultiTenant;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// The upgrade note's query lists the tenants whose status is not the one their open dunning records give, on the migrated
/// schema and in a read-only transaction.
/// </summary>
[Collection("BillingSettlement")]
[Trait("Category", "Integration")]
public sealed class TenantStatusByDunningQueryTests(BillingSettlementFixture fixture, ITestOutputHelper output)
{
    /// <summary>The upgrade note's query, verbatim from the CHANGELOG (there it is indented under its bullet).</summary>
    private const string UpgradeNoteQuery = """
        SELECT t.tenant_id, t.name, s.name AS status, COALESCE(w.stage, 'Active') AS status_by_dunning
        FROM tenants t
        JOIN (VALUES (0, 'Active'), (1, 'Suspended'), (3, 'Warning'), (4, 'Degraded'), (5, 'PendingDeletion'))
          AS s(status, name) ON s.status = t.status
        LEFT JOIN LATERAL (
          SELECT d.current_stage AS stage FROM dunning_records d
          WHERE d.tenant_id = t.tenant_id AND d.is_active
          ORDER BY array_position(ARRAY['PendingDeletion', 'Suspended', 'Degraded', 'Warning'], d.current_stage::text)
          LIMIT 1) AS w ON TRUE
        LEFT JOIN tenants p ON p.tenant_id = t.parent_tenant_id
        WHERE s.name <> COALESCE(w.stage, 'Active') AND NOT (t.type = 2 AND p.type IS NOT DISTINCT FROM 1)
        ORDER BY t.tenant_id;
        """;

    private readonly PostgresTenantStore _tenants = new(fixture.DataSource);
    private readonly PostgresDunningStore _dunning = new(fixture.DataSource);
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

    [Fact]
    public async Task UpgradeNoteQuery_ShouldListOnlyTenantsOffTheirWorstOpenStage_WhenRunBeforeAndAfterTheStatusIsSet()
    {
        await TenantAsync("match", TenantStatus.Suspended, [Open(TenantStatus.Warning), Open(TenantStatus.Suspended)]);
        await TenantAsync("nothing open", TenantStatus.Active, [Closed(TenantStatus.Suspended)]);
        await TenantAsync("deleted", TenantStatus.Deleted, [Open(TenantStatus.Suspended)]);
        var partner = await TenantAsync("partner", TenantStatus.Active, [], TenantType.Partner);
        await TenantAsync("partner customer", TenantStatus.Active, [Open(TenantStatus.Suspended)], parent: partner);

        var lighter = await TenantAsync(
            "lighter", TenantStatus.Warning, [Open(TenantStatus.Warning), Open(TenantStatus.Suspended), Open(TenantStatus.Degraded)]);
        var pendingDeletion = await TenantAsync(
            "pending deletion", TenantStatus.Suspended, [Open(TenantStatus.Suspended), Open(TenantStatus.PendingDeletion)]);
        var paused = await TenantAsync("paused", TenantStatus.Active, [Open(TenantStatus.Degraded, isPaused: true)]);
        var byHand = await TenantAsync("by hand", TenantStatus.Suspended, [Closed(TenantStatus.Warning)]);

        (await RunAsync()).Should().BeEquivalentTo(
        [
            "lighter | Warning | Suspended",
            "pending deletion | Suspended | PendingDeletion",
            "paused | Active | Degraded",
            "by hand | Suspended | Active",
        ]);

        await _tenants.UpdateStatusAsync(lighter, TenantStatus.Suspended);
        await _tenants.UpdateStatusAsync(pendingDeletion, TenantStatus.PendingDeletion);
        await _tenants.UpdateStatusAsync(paused, TenantStatus.Degraded);
        await _tenants.UpdateStatusAsync(byHand, TenantStatus.Active);

        (await RunAsync()).Should().BeEmpty("a tenant set to the status the query gives leaves the list");
    }

    [Fact]
    public async Task UpgradeNote_ShouldCarryTheTestedQuery_WhenTheChangelogIsRead()
    {
        (await UpgradeNote.CarriesAsync(UpgradeNoteQuery))
            .Should().BeTrue("the upgrade note carries the query tested above");
    }

    /// <summary>The rows of this test's tenants: the database is shared with the other tests of the collection.</summary>
    private async Task<List<string>> RunAsync()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SET TRANSACTION READ ONLY";
        await command.ExecuteNonQueryAsync();

        command.CommandText = UpgradeNoteQuery;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        output.WriteLine(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)));
        while (await reader.ReadAsync())
        {
            if (_names.ContainsKey(reader.GetString(0)))
                rows.Add($"{reader.GetString(1)} | {reader.GetString(2)} | {reader.GetString(3)}");
        }

        rows.ForEach(output.WriteLine);
        output.WriteLine($"({rows.Count} rows)");
        return rows;
    }

    private async Task<string> TenantAsync(
        string name, TenantStatus status, StoredRecord[] records, TenantType type = TenantType.Customer, string? parent = null)
    {
        var tenant = BillingRows.NewTenant();
        _names.Add(tenant.Value, name);
        await _tenants.UpsertAsync(new Tenant
        {
            TenantId = tenant.Value,
            Name = name,
            Status = status,
            Type = type,
            ParentTenantId = parent,
            Options = new TenantOptions(),
            Metadata = new Dictionary<string, string>(),
            CreatedAt = BillingRows.T0,
            UpdatedAt = BillingRows.T0,
        });
        foreach (var record in records)
        {
            var row = BillingRows.Record(tenant, EntityId.New(), record.Stage, record.IsActive);
            row.IsPaused = record.IsPaused;
            await _dunning.UpsertAsync(row, default);
        }

        return tenant.Value;
    }

    private static StoredRecord Open(TenantStatus stage, bool isPaused = false) => new(stage, IsActive: true, isPaused);

    private static StoredRecord Closed(TenantStatus stage) => new(stage, IsActive: false, IsPaused: false);

    private sealed record StoredRecord(TenantStatus Stage, bool IsActive, bool IsPaused);
}
