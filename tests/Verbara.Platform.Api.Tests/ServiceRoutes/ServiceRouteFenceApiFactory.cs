using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Authz;
using Verbara.Platform.Audit;

namespace Verbara.Platform.Api.Tests.ServiceRoutes;

/// <summary>
/// The authenticated test host (every Pro feature licensed, the Customer test tenant seeded) with what the service
/// routes need to answer as they do in a real stack: a known service key (or none), an agent the agent-tenant
/// lookup knows, a substitute audit service the hub-audit route writes to, and, when set, the forwarded-header trust
/// of <c>ForwardedHeaders:TrustedProxies</c>. Each handler the fence must stop is observable: a 421 test asserts
/// <see cref="Agents"/> was not asked and <see cref="Audit"/> received nothing.
/// </summary>
internal sealed class ServiceRouteFenceApiFactory : AuthenticatedPlatformApiFactory
{
    public const string DefaultServiceKey = "service-route-fence-test-key-0123456789abcdef";
    public const string KnownAgentId = "agent-fence-known";

    /// <summary>The configured <c>Services:ServiceKey</c>; <c>null</c> leaves it unset.</summary>
    public string? ServiceKey { get; init; } = DefaultServiceKey;

    /// <summary>The <c>ForwardedHeaders:TrustedProxies</c> networks (CIDR); empty leaves forwarding off.</summary>
    public IReadOnlyList<string> TrustedProxies { get; init; } = [];

    public KnownAgentResolver Agents { get; } = new();

    public IAuditService Audit { get; } = Substitute.For<IAuditService>();

    private Dictionary<string, string?> Settings()
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (ServiceKey is not null)
            settings["Services:ServiceKey"] = ServiceKey;
        for (var i = 0; i < TrustedProxies.Count; i++)
            settings[$"ForwardedHeaders:TrustedProxies:{i}"] = TrustedProxies[i];
        return settings;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in Settings())
            builder.UseSetting(key, value);

        builder.ConfigureTestServices(services =>
        {
            foreach (var d in services.Where(d => d.ServiceType == typeof(CachedAgentTenantResolver)).ToList())
                services.Remove(d);
            services.AddSingleton<CachedAgentTenantResolver>(Agents);

            foreach (var d in services.Where(d => d.ServiceType == typeof(IAuditService)).ToList())
                services.Remove(d);
            services.AddSingleton(Audit);
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(Settings()));
        return base.CreateHost(builder);
    }

    /// <summary>How many times the Api asked the audit service to record an entry.</summary>
    public int AuditWrites() => Audit.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IAuditService.RecordAsync));

    /// <summary>The agent-tenant lookup behind the route: knows <see cref="KnownAgentId"/>, counts every lookup.</summary>
    internal sealed class KnownAgentResolver() : CachedAgentTenantResolver(
        NpgsqlDataSource.Create("Host=unused.invalid"), new MemoryCache(new MemoryCacheOptions()),
        NullLogger<CachedAgentTenantResolver>.Instance)
    {
        private int _lookups;

        public int Lookups => Volatile.Read(ref _lookups);

        protected override Task<string?> LookupTenantIdAsync(string agentId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lookups);
            return Task.FromResult(agentId == KnownAgentId ? TestTenantId : null);
        }
    }
}
