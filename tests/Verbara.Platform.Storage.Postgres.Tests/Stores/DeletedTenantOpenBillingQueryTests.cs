using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Pro.MultiTenant;
using Xunit.Abstractions;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// tenant-delete-settles-billing task 3.1 (design Q3): the upgrade note's query lists the tenants deleted before this
/// change that still hold open billing, on the migrated schema and in a read-only transaction.
/// </summary>
[Collection("BillingSettlement")]
[Trait("Category", "Integration")]
public sealed class DeletedTenantOpenBillingQueryTests(BillingSettlementFixture fixture, ITestOutputHelper output)
{
    /// <summary>The upgrade note's query, verbatim from the CHANGELOG (there it is indented under its bullet).</summary>
    private const string UpgradeNoteQuery = """
        SELECT * FROM (
          SELECT t.tenant_id, t.name,
            (SELECT count(*) FROM invoices i
              WHERE i.tenant_id = t.tenant_id AND i.status IN (0, 1)) AS open_invoices,
            (SELECT count(*) FROM dunning_records d
              WHERE d.tenant_id = t.tenant_id AND d.is_active) AS active_dunning_records
          FROM tenants t WHERE t.status = 2
        ) AS deleted_tenants
        WHERE open_invoices > 0 OR active_dunning_records > 0
        ORDER BY tenant_id;
        """;

    private readonly PostgresTenantStore _tenants = new(fixture.DataSource);
    private readonly PostgresInvoiceStore _invoices = new(fixture.DataSource);
    private readonly PostgresDunningStore _dunning = new(fixture.DataSource);

    [Fact]
    public async Task UpgradeNoteQuery_ShouldListOnlyDeletedTenantsWithOpenBilling_WhenRunBeforeAndAfterTheirSettlement()
    {
        var draft = await TenantAsync("draft", TenantStatus.Deleted, InvoiceStatus.Draft);
        var issued = await TenantAsync("issued", TenantStatus.Deleted, InvoiceStatus.Issued, recordIsActive: true);
        var recordOnly = await TenantAsync("record-only", TenantStatus.Deleted, InvoiceStatus.Paid, recordIsActive: true);
        await TenantAsync("closed", TenantStatus.Deleted, InvoiceStatus.Void, recordIsActive: false);
        await TenantAsync("paid", TenantStatus.Deleted, InvoiceStatus.Paid);
        await TenantAsync("live", TenantStatus.Active, InvoiceStatus.Issued, recordIsActive: true);
        await TenantAsync("suspended", TenantStatus.Suspended, InvoiceStatus.Draft);

        (await RunAsync()).Should().BeEquivalentTo(
        [
            $"{draft.Value} | draft | 1 | 0",
            $"{issued.Value} | issued | 1 | 1",
            $"{recordOnly.Value} | record-only | 0 | 1",
        ]);

        var writer = new PostgresTenantBillingSettlementWriter(fixture.DataSource);
        foreach (var tenant in new[] { draft, issued, recordOnly })
        {
            await writer.SettleAsync(
                tenant, true, BillingRows.T0.AddDays(20), r => Entry(tenant, r.DunningId), i => Entry(tenant, i.InvoiceId.Value), default);
        }

        (await RunAsync()).Should().BeEmpty("a settled tenant leaves the list");
    }

    [Fact]
    public async Task UpgradeNote_ShouldCarryTheTestedQuery_WhenTheChangelogIsRead()
    {
        var changelog = await File.ReadAllTextAsync(RepositoryFile("CHANGELOG.md"));

        changelog.ReplaceLineEndings("\n").Replace("\n  ", "\n", StringComparison.Ordinal)
            .Contains($"```sql\n{UpgradeNoteQuery.ReplaceLineEndings("\n")}\n```", StringComparison.Ordinal)
            .Should().BeTrue("the upgrade note carries the query tested above");
    }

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
            rows.Add($"{reader.GetString(0)} | {reader.GetString(1)} | {reader.GetInt64(2)} | {reader.GetInt64(3)}");
        rows.ForEach(output.WriteLine);
        output.WriteLine($"({rows.Count} rows)");
        return rows;
    }

    private async Task<TenantId> TenantAsync(string name, TenantStatus status, InvoiceStatus invoiceStatus, bool? recordIsActive = null)
    {
        var tenant = BillingRows.NewTenant();
        await _tenants.UpsertAsync(new Tenant
        {
            TenantId = tenant.Value,
            Name = name,
            Status = status,
            Type = TenantType.Customer,
            ParentTenantId = null,
            Options = new TenantOptions(),
            Metadata = new Dictionary<string, string>(),
            CreatedAt = BillingRows.T0,
            UpdatedAt = BillingRows.T0,
        });
        var invoice = BillingRows.Invoice(tenant, invoiceStatus);
        await _invoices.SaveAsync(invoice, default);
        if (recordIsActive is { } isActive)
            await _dunning.UpsertAsync(BillingRows.Record(tenant, invoice.InvoiceId, isActive: isActive), default);
        return tenant;
    }

    private static AuditEntry Entry(TenantId tenant, string target) => new()
    {
        EntryId = EntityId.New(),
        TenantId = tenant,
        Category = "billing",
        Action = "billing.test",
        ActorId = "tester",
        TargetId = target,
        TargetType = "invoice",
        OccurredAt = BillingRows.T0,
    };

    private static string RepositoryFile(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Join(directory.FullName, name);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"No {name} above {AppContext.BaseDirectory}.");
    }
}
