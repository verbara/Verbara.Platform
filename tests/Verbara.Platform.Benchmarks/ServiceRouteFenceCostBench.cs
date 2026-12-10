// Verbara.Platform.Benchmarks — service-routes-listen-inside task 2.5: the per-request cost of the service-route fence
// (verbara-meta/ADR-0030 §2, M-cost; design § Risks "Hot-path cost", D2). verbara-lab cell
// platform/service-route-fence-cost (PLT-SRI-09); frozen predictions: that cell's predictions.md (sha256 7d8dc16b…).
//
// Drives the Api's request pipeline in process with TestServer (server.SendAsync, no sockets), on the authenticated
// test host of Verbara.Platform.Api.Tests (in-memory stores, a seeded admin API key, every Pro feature licensed):
//   PublicHealth        = GET /health, Connection.LocalPort 5000;
//   PublicAdminRoute    = GET /api/v1/admin/users with the admin API key and X-Tenant-Id, Connection.LocalPort 5000;
//   ServiceAgentTenant  = GET /api/v1/internal/agent-tenant/<id> with X-Service-Key, Connection.LocalPort 5001,
//                         against an in-memory agent lookup that knows <id> (200).
// Each operation checks the status it expects and throws otherwise, so a 4xx/5xx can never pass for a cheap request.
// The class calls only APIs that exist at both commits, so the same file builds at the baseline (A, the merge base
// 8e4b0155, no fence) and at the candidate (B, 332cf2b5, the fence).
//
// PREDICTION (written before the run, committed before the run, not edited after it):
//   on the public benchmarks B allocates within 64 B/op of A and its median is within 1 µs of A's; on the service
//   benchmark B allocates within 256 B/op of A.
//
// FLIP RULE (bytes decide, time informs):
//   if both B runs of any benchmark allocate more than the larger A by more than 1 KiB or 10 %, stop, record it in
//   tasks.md and return D2 to review before Phase C; a time gap over 20 µs per request is recorded and raised to the
//   owner and does not stop the change by itself.
//
// ORDER: 1-A, 2-B, 3-A, 4-B, each its own process, and 5-C, the negative control: B with the fence run twice per
// request (a second app.UseMiddleware<ServiceRouteFenceMiddleware>() line right after the first in Program.cs), which
// must show a measurable gap or the instrument is blind.
//
// Repro: dotnet run -c Release --project tests/Verbara.Platform.Benchmarks -- --filter '*ServiceRouteFenceCostBench*'

using System.Net;
using BenchmarkDotNet.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Verbara.Platform.Api.Authz;
using Verbara.Platform.Api.Tests;

namespace Verbara.Platform.Benchmarks;

// GlobalCleanup disposes the factory; BenchmarkDotNet owns the instance's lifetime, not IDisposable.
#pragma warning disable CA1001
[MemoryDiagnoser]
public class ServiceRouteFenceCostBench
{
    private const int PublicPort = 5000;
    private const int InternalPort = 5001;
    private const string AdminPath = "/api/v1/admin/users";

    private FenceCostFactory? _factory;
    private TestServer _server = null!;

    [GlobalSetup]
    public void Setup()
    {
        _factory = new FenceCostFactory();
        _server = _factory.Server;
        // Warm every path once and prove each answers what the benchmark expects before BenchmarkDotNet times it.
        Expect(PublicHealthCore(), HttpStatusCode.OK, "health");
        Expect(PublicAdminRouteCore(), HttpStatusCode.OK, "admin");
        Expect(ServiceAgentTenantCore(), HttpStatusCode.OK, "service");
    }

    [GlobalCleanup]
    public void Cleanup() => _factory?.Dispose();

    [Benchmark]
    public async Task<int> PublicHealth() => Check(await PublicHealthCore().ConfigureAwait(false), 200);

    [Benchmark]
    public async Task<int> PublicAdminRoute() => Check(await PublicAdminRouteCore().ConfigureAwait(false), 200);

    [Benchmark]
    public async Task<int> ServiceAgentTenant() => Check(await ServiceAgentTenantCore().ConfigureAwait(false), 200);

    private Task<HttpContext> PublicHealthCore() => _server.SendAsync(ctx =>
    {
        ctx.Connection.LocalPort = PublicPort;
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/health";
    });

    private Task<HttpContext> PublicAdminRouteCore() => _server.SendAsync(ctx =>
    {
        ctx.Connection.LocalPort = PublicPort;
        ctx.Request.Method = "GET";
        ctx.Request.Path = AdminPath;
        ctx.Request.Headers.Authorization = "Bearer " + AuthenticatedPlatformApiFactory.TestApiKey;
        ctx.Request.Headers["X-Tenant-Id"] = AuthenticatedPlatformApiFactory.TestTenantId;
    });

    private Task<HttpContext> ServiceAgentTenantCore() => _server.SendAsync(ctx =>
    {
        ctx.Connection.LocalPort = InternalPort;
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/v1/internal/agent-tenant/" + FenceCostFactory.KnownAgentId;
        ctx.Request.Headers["X-Service-Key"] = FenceCostFactory.ServiceKey;
        ctx.Request.Headers["X-Tenant-Id"] = AuthenticatedPlatformApiFactory.TestTenantId;
    });

    private static int Check(HttpContext context, int expected)
    {
        var status = context.Response.StatusCode;
        if (status != expected)
            throw new InvalidOperationException($"{context.Request.Path} answered {status}, expected {expected}");
        return status;
    }

    private static void Expect(Task<HttpContext> send, HttpStatusCode expected, string name)
    {
        var context = send.GetAwaiter().GetResult();
        if (context.Response.StatusCode != (int)expected)
        {
            using var reader = new StreamReader(context.Response.Body);
            throw new InvalidOperationException(
                $"warm-up {name}: {context.Response.StatusCode}, expected {(int)expected}: {reader.ReadToEnd()}");
        }

        Console.WriteLine($"// FENCE-COST warm-up {name} {context.Request.Path} -> {context.Response.StatusCode}");
    }

    /// <summary>The authenticated test host with a known service key, an in-memory agent lookup and quiet logs.</summary>
    private sealed class FenceCostFactory : AuthenticatedPlatformApiFactory
    {
        public const string ServiceKey = "service-route-fence-cost-key-0123456789abcdef";
        public const string KnownAgentId = "agent-fence-cost";

        private static Dictionary<string, string?> Settings() => new(StringComparer.Ordinal)
        {
            ["Services:ServiceKey"] = ServiceKey,
            // Request logging to the console would time the console, not the pipeline; the same in every arm.
            ["Logging:LogLevel:Default"] = "Warning",
            ["Logging:LogLevel:Microsoft"] = "Warning",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
        };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in Settings())
                builder.UseSetting(key, value);

            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(CachedAgentTenantResolver)).ToList())
                    services.Remove(d);
                services.AddSingleton<CachedAgentTenantResolver>(new KnownAgentResolver());
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(Settings()));
            return base.CreateHost(builder);
        }

        private sealed class KnownAgentResolver() : CachedAgentTenantResolver(
            NpgsqlDataSource.Create("Host=unused.invalid"), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<CachedAgentTenantResolver>.Instance)
        {
            protected override Task<string?> LookupTenantIdAsync(string agentId, CancellationToken cancellationToken) =>
                Task.FromResult(agentId == KnownAgentId ? TestTenantId : null);
        }
    }
}
#pragma warning restore CA1001
