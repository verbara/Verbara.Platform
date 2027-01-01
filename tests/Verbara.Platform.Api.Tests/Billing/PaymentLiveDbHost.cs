using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Conversations;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>One host for the tests that pay an invoice through the real route on a real, migrated Postgres.</summary>
[CollectionDefinition(Name)]
public sealed class PaymentLiveDbGroup : ICollectionFixture<PaymentLiveDbHost>
{
    public const string Name = "payment-live-db";
}

/// <summary>
/// The Api over one migrated database, with a recorder of lifecycle callbacks and two hooks that a test arms and that run
/// once: one between the route's read of a tenant and its writes, and one that ends the request while the payment runs.
/// Each test uses tenants of its own.
/// </summary>
public sealed class PaymentLiveDbHost : IAsyncLifetime, IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly ConversationClockReconcileLiveDbTests.PostgresContainer _postgres = new();
    private readonly PlatformAdminApiFactory _seed = new();
    private readonly Hooks _hooks = new();
    private WebApplicationFactory<Program>? _factory;
    private NpgsqlDataSource? _db;
    private HttpClient? _admin;

    /// <summary>A client of a Platform administrator.</summary>
    public HttpClient Admin => _admin!;

    public IServiceProvider Services => _factory!.Services;

    internal TenantLifecycleRecorder Lifecycle { get; } = new();

    public async Task InitializeAsync()
    {
        await _postgres.InitializeAsync();
        var connectionString = _postgres.ConnectionStringFor("postgres");
        DatabaseMigrationService.ApplyMigrations(connectionString);
        _db = NpgsqlDataSource.Create(connectionString);
        _factory = _seed.WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Postgres", connectionString);
            b.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new RequestTokenFilter(_hooks));
                services.AddSingleton<ITenantLifecycleHandler>(Lifecycle);
                Decorate<ITenantStore>(services, inner => new HookedTenantStore(inner, _hooks));
                Decorate<ITenantDunningWriter>(services, inner => new HookedDunningWriter(inner, _hooks));
            });
        });
        _admin = PlatformAdminApiFactory.CreatePlatformAdminClient(_factory);
    }

    public async Task DisposeAsync()
    {
        Dispose();
        await _postgres.DisposeAsync();
    }

    public void Dispose()
    {
        _admin?.Dispose();
        _factory?.Dispose();
        _seed.Dispose();
        _db?.Dispose();
    }

    public HttpClient CreateClient() => _factory!.CreateClient();

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Runs <paramref name="action"/> once, after the next read of <paramref name="tenant"/> and before its reader has it.</summary>
    public void AfterNextReadOf(string tenant, Func<Task> action) => _hooks.AfterRead = (tenant, action);

    /// <summary>Ends the next payment's request when its unit starts. Returns whether that happened.</summary>
    public async Task<bool> PayAndLeaveAsync(string tenant, string invoice)
    {
        using var left = new CancellationTokenSource();
        _hooks.RequestToken = left;
        try
        {
            // What the request answers is not asserted: its client is gone.
            using var response = await Admin.PostAsync(PayRoute(tenant, invoice), content: null);
        }
        catch (OperationCanceledException)
        {
            // As above.
        }
        finally
        {
            _hooks.RequestToken = null;
        }

        return left.IsCancellationRequested;
    }

    /// <summary>Makes every status write of <paramref name="tenant"/> fail in the database while <paramref name="action"/> runs.</summary>
    public async Task WhileItsStatusCannotBeWrittenAsync(string tenant, Func<Task> action)
    {
        await ExecuteAsync(
            $"""
             CREATE FUNCTION refuse_status() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'status refused'; END $$;
             CREATE TRIGGER refuse_status BEFORE UPDATE ON tenants FOR EACH ROW WHEN (OLD.tenant_id = '{tenant}') EXECUTE FUNCTION refuse_status();
             """);
        try
        {
            await action();
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER refuse_status ON tenants; DROP FUNCTION refuse_status();");
        }
    }

    public async Task<string> SeedTenantAsync(
        TenantStatus status,
        TenantType type = TenantType.Customer,
        string parent = PlatformAdminApiFactory.HostTenantId)
    {
        var id = $"pay-{Guid.NewGuid():N}";
        await Get<ITenantStore>().UpsertAsync(new Tenant
        {
            TenantId = id,
            Name = id,
            Status = status,
            Type = type,
            ParentTenantId = parent,
            CreatedAt = T0,
            UpdatedAt = T0,
        });
        return id;
    }

    /// <summary>An issued, overdue invoice. Its id is returned.</summary>
    public async Task<string> SeedInvoiceAsync(string tenant)
    {
        var invoice = new Invoice
        {
            InvoiceId = EntityId.New(),
            TenantId = new TenantId(tenant),
            PeriodStart = T0.AddMonths(-1),
            PeriodEnd = T0,
            Currency = "USD",
            LineItems = [],
            Subtotal = 7m,
            Total = 7m,
            Status = InvoiceStatus.Issued,
            GeneratedAt = T0,
            IssuedAt = T0,
            DueDate = T0.AddDays(30),
            PaymentStatus = PaymentStatus.Overdue,
        };
        await Get<IInvoiceStore>().SaveAsync(invoice, CancellationToken.None);
        return invoice.InvoiceId.Value;
    }

    /// <summary>An issued, overdue invoice with an open record at <paramref name="stage"/>. The invoice's id is returned.</summary>
    public async Task<string> SeedOverdueAsync(string tenant, TenantStatus stage, bool isPaused = false)
    {
        var invoice = await SeedInvoiceAsync(tenant);
        await Get<IDunningStore>().UpsertAsync(new DunningRecord
        {
            DunningId = $"dunning-{invoice}",
            TenantId = tenant,
            InvoiceId = invoice,
            CurrentStage = stage,
            StartedAt = T0.AddDays(30),
            IsPaused = isPaused,
            IsActive = true,
        });
        return invoice;
    }

    public async Task<(HttpStatusCode Status, string Body)> PayAsync(string tenant, string invoice)
    {
        using var response = await Admin.PostAsync(PayRoute(tenant, invoice), content: null);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public async Task DeleteTenantAsync(string tenant)
    {
        using var response = await Admin.DeleteAsync(new Uri($"/api/v1/management/tenants/{tenant}", UriKind.Relative));
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public async Task<TenantStatus?> StatusAsync(string tenant) => (await Get<ITenantStore>().GetAsync(tenant))?.Status;

    public async Task<Invoice> InvoiceAsync(string tenant, string invoice) =>
        (await Get<IInvoiceStore>().GetByIdAsync(new TenantId(tenant), EntityId.From(invoice), CancellationToken.None))!;

    public async Task<DunningRecord> RecordAsync(string invoice) => (await Get<IDunningStore>().GetByInvoiceAsync(invoice))!;

    /// <summary>Asserts that the invoice is paid and its record closed.</summary>
    public async Task ShouldBePaidAsync(string tenant, string invoice)
    {
        var stored = await InvoiceAsync(tenant, invoice);
        stored.Status.Should().Be(InvoiceStatus.Paid);
        stored.PaymentStatus.Should().Be(PaymentStatus.Current);
        stored.PaidAt.Should().NotBeNull();
        var record = await RecordAsync(invoice);
        record.IsActive.Should().BeFalse();
        record.ResolvedAt.Should().NotBeNull();
    }

    /// <summary>The tenant's <c>billing.invoice.paid</c> entries, oldest first: each side as payment, invoice and tenant status.</summary>
    public async Task<IReadOnlyList<(string Before, string After)>> PaidEntriesAsync(string tenant)
    {
        var entries = await Get<IAuditStore>().SearchAsync(
            new TenantId(tenant), new AuditQuery(Action: BillingAuditEventTypes.InvoicePaid), CancellationToken.None);
        return [.. entries.Items.OrderBy(e => e.OccurredAt).Select(e => (SideOf(e.Changes!.Before), SideOf(e.Changes.After)))];

        static string SideOf(JsonElement? side)
        {
            if (side is not { } value)
                throw new InvalidOperationException("The entry has no such side.");
            var (payment, invoice, status) = (
                value.GetProperty("payment_status"), value.GetProperty("invoice_status"), value.GetProperty("tenant_status"));
            return $"{payment} {invoice} {status}";
        }
    }

    private static Uri PayRoute(string tenant, string invoice) =>
        new($"/api/v1/management/invoices/{invoice}/pay?tenantId={tenant}", UriKind.Relative);

    private async Task ExecuteAsync(string sql)
    {
        await using var cmd = _db!.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private static void Decorate<T>(IServiceCollection services, Func<T, T> decorate)
        where T : class
    {
        var inner = services.Last(d => d.ServiceType == typeof(T));
        services.AddSingleton(sp => decorate((T)(inner.ImplementationInstance
            ?? inner.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!))));
    }

    private sealed class Hooks
    {
        public (string Tenant, Func<Task> Action)? AfterRead { get; set; }

        public CancellationTokenSource? RequestToken { get; set; }
    }

    private sealed class RequestTokenFilter(Hooks hooks) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, inner) =>
            {
                if (hooks.RequestToken is { } source)
                    context.RequestAborted = source.Token;
                await inner(context);
            });
            next(app);
        };
    }

    private sealed class HookedTenantStore(ITenantStore inner, Hooks hooks) : ITenantStore
    {
        public async ValueTask<Tenant?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            var tenant = await inner.GetAsync(tenantId, cancellationToken);
            if (hooks.AfterRead is { } hook && hook.Tenant == tenantId)
            {
                hooks.AfterRead = null;
                await hook.Action();
            }

            return tenant;
        }

        public ValueTask UpdateStatusAsync(string tenantId, TenantStatus status, CancellationToken cancellationToken = default) =>
            inner.UpdateStatusAsync(tenantId, status, cancellationToken);

        public ValueTask<IReadOnlyList<Tenant>> GetAllActiveAsync(CancellationToken cancellationToken = default) =>
            inner.GetAllActiveAsync(cancellationToken);

        public ValueTask UpsertAsync(Tenant tenant, CancellationToken cancellationToken = default) =>
            inner.UpsertAsync(tenant, cancellationToken);

        public ValueTask<Tenant?> GetHostTenantAsync(CancellationToken cancellationToken = default) =>
            inner.GetHostTenantAsync(cancellationToken);

        public ValueTask<IReadOnlyList<Tenant>> GetChildrenAsync(string parentTenantId, CancellationToken cancellationToken = default) =>
            inner.GetChildrenAsync(parentTenantId, cancellationToken);
    }

    private sealed class HookedDunningWriter(ITenantDunningWriter inner, Hooks hooks) : ITenantDunningWriter
    {
        public Task<DunningWriteResult> OpenAsync(DunningRecord record, CancellationToken ct) => inner.OpenAsync(record, ct);

        public Task<DunningWriteResult> MoveStageAsync(
            TenantId tenantId,
            string dunningId,
            TenantStatus fromStage,
            TenantStatus toStage,
            PaymentStatus? payment,
            DateTimeOffset at,
            CancellationToken ct) =>
            inner.MoveStageAsync(tenantId, dunningId, fromStage, toStage, payment, at, ct);

        public async Task<DunningPaymentResult> PayAsync(
            TenantId tenantId, EntityId invoiceId, DateTimeOffset paidAt, bool isPartnerCustomer, CancellationToken ct)
        {
            if (hooks.RequestToken is { } source)
                await source.CancelAsync();
            return await inner.PayAsync(tenantId, invoiceId, paidAt, isPartnerCustomer, ct);
        }
    }
}
