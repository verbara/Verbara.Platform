using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Audit;
using Verbara.Platform.Billing;
using Verbara.Platform.Core;
using Verbara.Platform.Storage.InMemory;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Tests.Billing;

/// <summary>
/// The host of <see cref="TenantDeleteBillingTests"/>: the real Api over the in-memory stores, a caller with a known
/// actor id and address, a recorder of lifecycle callbacks, a tenant store that refuses an <c>Active</c> child as
/// Postgres does, and faults that a test arms and that fire once.
/// </summary>
public sealed class TenantDeleteBillingHost : IDisposable
{
    public const string ActorId = "platform-admin-user";
    public const string CallerIp = "203.0.113.7";

    private readonly PlatformAdminApiFactory _seed = new();
    private readonly WebApplicationFactory<Program> _factory;

    public TenantDeleteBillingHost()
    {
        _factory = _seed.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(new CallerFilter(Faults));
            services.AddSingleton<IClaimsTransformation, ActorClaim>();
            services.AddSingleton<ITenantLifecycleHandler>(Recorder);

            var tenants = new InMemoryTenantStore();
            Replace<ITenantStore>(services, _ => new PostgresLikeTenantStore(tenants, Faults));
            Replace<ITenantIdRegistry>(services, _ => new InMemoryTenantIdRegistry(tenants));
            Replace<ITenantBillingSettlementWriter>(services, sp => new FaultyWriter(
                new InMemoryTenantBillingSettlementWriter(
                    sp.GetRequiredService<InMemoryInvoiceStore>(),
                    sp.GetRequiredService<InMemoryDunningStore>(),
                    sp.GetRequiredService<InMemoryAuditStore>(),
                    Faults.OnEntry),
                Faults));
        }));
        Client = PlatformAdminApiFactory.CreatePlatformAdminClient(_factory);
    }

    public HttpClient Client { get; }

    public IServiceProvider Services => _factory.Services;

    internal TenantLifecycleRecorder Recorder { get; } = new();

    internal FaultSwitch Faults { get; } = new();

    public void Dispose()
    {
        Client.Dispose();
        _factory.Dispose();
        _seed.Dispose();
    }

    private static void Replace<T>(IServiceCollection services, Func<IServiceProvider, T> factory)
        where T : class
    {
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(T)).ToList())
            services.Remove(descriptor);
        services.AddSingleton(factory);
    }

    internal sealed class FaultSwitch
    {
        private string? _entryAction;
        private int _writer;

        /// <summary>Set by a test that cancels the request inside the status write or, without one, inside the settlement.</summary>
        public CancellationTokenSource? RequestToken { get; set; }

        /// <summary>Whether the route's own token was cancelled once the status write returned.</summary>
        public bool CancelledInsideStatusWrite { get; set; }

        /// <summary>The next settlement fails before it writes anything.</summary>
        public void FailNextSettlement() => Interlocked.Exchange(ref _writer, 1);

        /// <summary>The next entry with this action cannot be written.</summary>
        public void FailNextEntry(string action) => Interlocked.Exchange(ref _entryAction, action);

        public void OnSettle()
        {
            if (Interlocked.Exchange(ref _writer, 0) == 1)
                throw new IOException("settlement failed");
            RequestToken?.Cancel();
        }

        public void OnEntry(AuditEntry entry)
        {
            if (Interlocked.CompareExchange(ref _entryAction, null, entry.Action) == entry.Action)
                throw new IOException("audit write failed");
        }
    }

    // TestServer has no remote address, and a management key has no "sub" claim: without these the caller an entry
    // names would be the fallback ("unknown", "system") whatever the code does.
    private sealed class CallerFilter(FaultSwitch faults) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, inner) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(CallerIp);
                if (faults.RequestToken is { } source)
                    context.RequestAborted = source.Token;
                await inner(context);
            });
            next(app);
        };
    }

    private sealed class ActorClaim : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            if (principal.FindFirst("sub") is null && principal.Identity is ClaimsIdentity { IsAuthenticated: true } identity)
                identity.AddClaim(new Claim("sub", ActorId));
            return Task.FromResult(principal);
        }
    }

    private sealed class FaultyWriter(ITenantBillingSettlementWriter inner, FaultSwitch faults) : ITenantBillingSettlementWriter
    {
        public Task SettleAsync(
            TenantId tenantId,
            bool writeOffIssued,
            DateTimeOffset closedAt,
            Func<ClosedDunningRecord, AuditEntry> dunningEntry,
            Func<VoidedInvoice, AuditEntry> invoiceEntry,
            CancellationToken ct)
        {
            faults.OnSettle();
            return inner.SettleAsync(tenantId, writeOffIssued, closedAt, dunningEntry, invoiceEntry, ct);
        }
    }

    // PostgresTenantStore checks the children before its guard, so it throws for a tenant already Deleted too; the
    // in-memory store does not.
    private sealed class PostgresLikeTenantStore(InMemoryTenantStore inner, FaultSwitch faults) : ITenantStore
    {
        public async ValueTask UpdateStatusAsync(string tenantId, TenantStatus status, CancellationToken cancellationToken = default)
        {
            if (status == TenantStatus.Deleted
                && (await inner.GetChildrenAsync(tenantId, cancellationToken)).Any(t => t.Status == TenantStatus.Active))
            {
                throw new InvalidOperationException("Cannot delete tenant with active children.");
            }

            await inner.UpdateStatusAsync(tenantId, status, cancellationToken);
            if (faults.RequestToken is { } source)
            {
                await source.CancelAsync();
                faults.CancelledInsideStatusWrite = cancellationToken.IsCancellationRequested;
            }
        }

        public ValueTask<Tenant?> GetAsync(string tenantId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<Tenant>> GetAllActiveAsync(CancellationToken cancellationToken = default) =>
            inner.GetAllActiveAsync(cancellationToken);

        public ValueTask UpsertAsync(Tenant tenant, CancellationToken cancellationToken = default) =>
            inner.UpsertAsync(tenant, cancellationToken);

        public ValueTask<Tenant?> GetHostTenantAsync(CancellationToken cancellationToken = default) =>
            inner.GetHostTenantAsync(cancellationToken);

        public ValueTask<IReadOnlyList<Tenant>> GetChildrenAsync(string parentTenantId, CancellationToken cancellationToken = default) =>
            inner.GetChildrenAsync(parentTenantId, cancellationToken);
    }
}
