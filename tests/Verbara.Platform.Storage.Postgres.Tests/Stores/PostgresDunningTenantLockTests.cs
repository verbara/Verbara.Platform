using Npgsql;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.Postgres.Stores;
using Verbara.Platform.Storage.TestSupport;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// The tenant's row is the lock of its dunning: a pause and a settlement wait while another transaction holds it, and
/// neither waits for another tenant's.
/// </summary>
[Collection("BillingSettlement")]
[Trait("Category", "Integration")]
public sealed class PostgresDunningTenantLockTests(BillingSettlementFixture fixture)
{
    private readonly PostgresDunningStore _dunning = new(fixture.DataSource);
    private readonly TenantId _tenant = BillingRows.NewTenant();

    public enum Writer
    {
        Pause,
        Settlement,
    }

    [Theory]
    [InlineData(Writer.Pause)]
    [InlineData(Writer.Settlement)]
    public async Task Write_ShouldWaitAndThenLand_WhenAnotherTransactionHoldsTheTenantsRow(Writer writer)
    {
        await SeedTenantAsync(_tenant);
        var record = BillingRows.Record(_tenant, EntityId.New());
        await _dunning.UpsertAsync(record);
        await using var holder = await fixture.DataSource.OpenConnectionAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await HoldAsync(holder, tx, _tenant);

        var write = Task.Run(() => WriteAsync(writer, _tenant));
        await ShouldBeBlockedByAsync(holder.ProcessID, write);

        (await _dunning.GetByInvoiceAsync(record.InvoiceId)).Should().BeEquivalentTo(record, "it has written nothing yet");
        await tx.CommitAsync();
        await write.WaitAsync(TimeSpan.FromSeconds(30));
        await ShouldHaveLandedAsync(writer, record);
    }

    [Theory]
    [InlineData(Writer.Pause)]
    [InlineData(Writer.Settlement)]
    public async Task Write_ShouldNotWait_WhenTheRowHeldIsAnotherTenants(Writer writer)
    {
        var other = BillingRows.NewTenant();
        await SeedTenantAsync(_tenant);
        await SeedTenantAsync(other);
        var record = BillingRows.Record(_tenant, EntityId.New());
        await _dunning.UpsertAsync(record);
        await using var holder = await fixture.DataSource.OpenConnectionAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await HoldAsync(holder, tx, other);

        await WriteAsync(writer, _tenant).WaitAsync(TimeSpan.FromSeconds(30));

        await ShouldHaveLandedAsync(writer, record);
    }

    [Theory]
    [InlineData(Writer.Pause)]
    [InlineData(Writer.Settlement)]
    public async Task Write_ShouldLand_WhenNoTenantIsStoredUnderTheId(Writer writer)
    {
        var record = BillingRows.Record(_tenant, EntityId.New());
        await _dunning.UpsertAsync(record);

        await WriteAsync(writer, _tenant);

        await ShouldHaveLandedAsync(writer, record);
    }

    // BillingRows.Record is paused, so the pause route's write that shows is a resume.
    private Task WriteAsync(Writer writer, TenantId tenant) => writer == Writer.Pause
        ? _dunning.SetPausedAsync(tenant.Value, isPaused: false)
        : new PostgresTenantBillingSettlementWriter(fixture.DataSource).SettleAsync(
            tenant,
            writeOffIssued: true,
            BillingRows.T0.AddDays(20),
            closed => new AuditEntry
            {
                EntryId = EntityId.New(),
                TenantId = tenant,
                Action = "billing.dunning.closed",
                Category = "billing",
                Severity = "warning",
                ActorId = "u-admin",
                ActorType = "user",
                TargetId = closed.InvoiceId,
                TargetType = "invoice",
                OccurredAt = BillingRows.T0.AddDays(20),
            },
            _ => throw new InvalidOperationException("no invoice is stored"),
            CancellationToken.None);

    private async Task ShouldHaveLandedAsync(Writer writer, DunningRecord record)
    {
        var stored = (await _dunning.GetByInvoiceAsync(record.InvoiceId))!;
        stored.IsActive.Should().Be(writer == Writer.Pause);
        stored.IsPaused.Should().Be(writer == Writer.Settlement);
    }

    private ValueTask SeedTenantAsync(TenantId tenant) => new PostgresTenantStore(fixture.DataSource).UpsertAsync(new Tenant
    {
        TenantId = tenant.Value,
        Name = tenant.Value,
        Status = TenantStatus.Suspended,
        Type = TenantType.Customer,
        CreatedAt = BillingRows.T0,
        UpdatedAt = BillingRows.T0,
    });

    // The status write of a tenant route takes the same lock.
    private static async Task HoldAsync(NpgsqlConnection connection, NpgsqlTransaction tx, TenantId tenant)
    {
        await using var cmd = new NpgsqlCommand("UPDATE tenants SET status = status WHERE tenant_id = @TenantId", connection, tx);
        cmd.Parameters.Add(new NpgsqlParameter("TenantId", tenant.Value));
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task ShouldBeBlockedByAsync(int holder, Task write)
    {
        for (var attempt = 0; attempt < 300 && !write.IsCompleted; attempt++)
        {
            await using var cmd = fixture.DataSource.CreateCommand(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE @Holder = ANY(pg_blocking_pids(pid)))");
            cmd.Parameters.Add(new NpgsqlParameter("Holder", holder));
            if ((bool)(await cmd.ExecuteScalarAsync())!)
                return;
            await Task.Delay(100);
        }

        write.IsCompleted.Should().BeFalse("the write must wait for the transaction that holds the tenant's row");
        Assert.Fail("The write neither finished nor waited for the holder within 30 s.");
    }
}
