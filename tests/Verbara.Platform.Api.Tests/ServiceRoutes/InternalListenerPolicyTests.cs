using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Verbara.Platform.Api.Tests.ServiceRoutes;

/// <summary>
/// service-routes-listen-inside, spec "The Api refuses to start in Production without its internal listener" (task
/// 1.3). The policy judges the addresses Kestrel binds after its own precedence, as verbara-lab PLT-SRI-07 measured
/// it on the runtime-deps 10.0 base image: any <c>Kestrel:Endpoints</c> entry replaces <c>urls</c> unless
/// <c>preferHostingUrls</c> is true; <c>urls</c> overrides <c>http_ports</c>; with neither, <c>http_ports</c> (the
/// image sets <c>ASPNETCORE_HTTP_PORTS=8080</c>) and only with none of them <c>http://localhost:5000</c>.
/// </summary>
public sealed class InternalListenerPolicyTests
{
    private const string Both = "http://+:5000;http://+:5001";

    private static ListenerSettings Settings(
        string? urls = null, string? httpPorts = null, string[]? endpoints = null, bool preferHostingUrls = false) =>
        new(urls, httpPorts, HttpsPorts: null, endpoints ?? [], preferHostingUrls);

    // ── Refused ─────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void RefusalFor_ShouldNameTheSettingThePortAndTheBoundAddress_WhenUrlsBindOnlyThePublicPort()
    {
        var refusal = InternalListenerPolicy.RefusalFor(null, Settings(urls: "http://+:5000"));

        refusal.Should().NotBeNull();
        refusal.Should().Contain("Services:InternalPort").And.Contain("5001").And.Contain("http://+:5000");
    }

    [Fact]
    public void RefusalFor_ShouldRefuse_WhenUrlsBindOnlyTheInternalPort()
    {
        var refusal = InternalListenerPolicy.RefusalFor(null, Settings(urls: "http://+:5001"));

        refusal.Should().NotBeNull().And.Contain("Services:InternalPort").And.Contain("http://+:5001");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("-1")]
    [InlineData("not-a-port")]
    public void RefusalFor_ShouldRefuse_WhenTheInternalPortIsNotAValidTcpPort(string internalPort)
    {
        var refusal = InternalListenerPolicy.RefusalFor(internalPort, Settings(urls: Both));

        refusal.Should().NotBeNull().And.Contain("Services:InternalPort").And.Contain(internalPort);
    }

    [Theory]
    [InlineData("http://+:5000")]
    [InlineData("http://+:5001")]
    public void RefusalFor_ShouldRefuse_WhenASingleKestrelEndpointReplacesTheImagesUrls(string endpoint)
    {
        var refusal = InternalListenerPolicy.RefusalFor(null, Settings(urls: Both, endpoints: [endpoint]));

        refusal.Should().NotBeNull("a Kestrel endpoint replaces urls, so only {0} is bound", endpoint);
        refusal.Should().Contain("Services:InternalPort").And.Contain(endpoint);
    }

    [Fact]
    public void RefusalFor_ShouldRefuseNamingTheImagesPort_WhenOnlyTheBaseImagesHttpPortsIsSet()
    {
        var refusal = InternalListenerPolicy.RefusalFor(null, Settings(httpPorts: "8080"));

        refusal.Should().NotBeNull().And.Contain("Services:InternalPort").And.Contain("8080");
    }

    [Fact]
    public void RefusalFor_ShouldRefuseNamingKestrelsDefault_WhenNoAddressIsSetAnywhere()
    {
        var refusal = InternalListenerPolicy.RefusalFor(null, ListenerSettings.None);

        refusal.Should().NotBeNull().And.Contain("Services:InternalPort").And.Contain("http://localhost:5000");
    }

    [Fact]
    public void RefusalFor_ShouldIgnoreHttpPorts_WhenUrlsIsSet()
    {
        var refusal = InternalListenerPolicy.RefusalFor(null, Settings(urls: "http://+:5000", httpPorts: "5001"));

        refusal.Should().NotBeNull("urls overrides HTTP_PORTS, so 5001 is not bound");
    }

    [Theory]
    [InlineData("http://+:5000;http://localhost:5001")]
    [InlineData("http://+:5000;http://127.0.0.1:5001")]
    [InlineData("http://+:5000;http://[::1]:5001")]
    public void RefusalFor_ShouldRefuse_WhenTheInternalPortIsBoundOnLoopbackOnly(string urls)
    {
        var refusal = InternalListenerPolicy.RefusalFor(null, Settings(urls: urls));

        refusal.Should().NotBeNull().And.Contain("Services:InternalPort").And.Contain("loopback");
    }

    [Fact]
    public void RefusalFor_ShouldAccept_WhenTheInternalPortIsAlsoBoundBeyondLoopback()
    {
        InternalListenerPolicy.RefusalFor(null, Settings(urls: "http://localhost:5000;http://localhost:5001;http://0.0.0.0:5001"))
            .Should().BeNull();
    }

    // ── Accepted ────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void RefusalFor_ShouldAccept_WhenUrlsBindBothPorts()
    {
        InternalListenerPolicy.RefusalFor(null, Settings(urls: Both)).Should().BeNull();
        InternalListenerPolicy.RefusalFor("5001", Settings(urls: Both, httpPorts: "8080")).Should().BeNull();
    }

    [Fact]
    public void RefusalFor_ShouldAccept_WhenAKestrelEndpointPairBindsBothPorts()
    {
        InternalListenerPolicy.RefusalFor(null, Settings(endpoints: ["http://+:5000", "http://+:5001"])).Should().BeNull();
    }

    [Theory]
    [InlineData("http://+:5000")]
    [InlineData("http://+:5001")]
    public void RefusalFor_ShouldAccept_WhenPreferHostingUrlsKeepsTheImagesUrlsOverASingleEndpoint(string endpoint)
    {
        InternalListenerPolicy.RefusalFor(null, Settings(urls: Both, endpoints: [endpoint], preferHostingUrls: true))
            .Should().BeNull();
    }

    [Fact]
    public void RefusalFor_ShouldAccept_WhenEndpointsOnBothPortsReplaceASingleAddressUrls()
    {
        InternalListenerPolicy.RefusalFor(null, Settings(urls: "http://+:5000", endpoints: ["http://+:5000", "http://+:5001"]))
            .Should().BeNull();
    }

    [Fact]
    public void RefusalFor_ShouldAccept_WhenHttpPortsAloneListsBothPorts()
    {
        InternalListenerPolicy.RefusalFor(null, Settings(httpPorts: "5000;5001")).Should().BeNull();
    }

    [Fact]
    public void RefusalFor_ShouldJudgeTheConfiguredPort_WhenServicesInternalPortIsSet()
    {
        InternalListenerPolicy.RefusalFor("6001", Settings(urls: "http://+:5000;http://+:6001")).Should().BeNull();
        InternalListenerPolicy.RefusalFor("6001", Settings(urls: Both)).Should().NotBeNull().And.Contain("6001");
    }

    // ── Reading the host's settings ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ReadSettings_ShouldReadEverySourceTheHostReads_WhenSetAsEnvironmentVariablesMapThem()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["URLS"] = Both,
            ["HTTP_PORTS"] = "8080",
            ["HTTPS_PORTS"] = "8443",
            ["PREFERHOSTINGURLS"] = "true",
            ["Kestrel:Endpoints:Pub:Url"] = "http://+:5000",
            ["Kestrel:Endpoints:Internal:Url"] = "http://+:5001",
        }).Build();

        var settings = InternalListenerPolicy.ReadSettings(configuration);

        settings.Urls.Should().Be(Both);
        settings.HttpPorts.Should().Be("8080");
        settings.HttpsPorts.Should().Be("8443");
        settings.PreferHostingUrls.Should().BeTrue();
        settings.EndpointUrls.Should().BeEquivalentTo("http://+:5000", "http://+:5001");
    }

    // ── After start: the addresses the server bound ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("http://[::]:5000")]
    [InlineData("http://[::]:5001")]
    public void RefusalForBoundAddresses_ShouldRefuse_WhenTheServerBoundOnlyOnePort(string bound)
    {
        var refusal = InternalListenerPolicy.RefusalForBoundAddresses(null, [bound]);

        refusal.Should().NotBeNull().And.Contain("Services:InternalPort").And.Contain("5001").And.Contain(bound);
    }

    [Fact]
    public void RefusalForBoundAddresses_ShouldAccept_WhenTheServerBoundBothPorts()
    {
        InternalListenerPolicy.RefusalForBoundAddresses(null, ["http://[::]:5000", "http://[::]:5001"]).Should().BeNull();
    }

    [Fact]
    public void StopUnlessBound_ShouldStopTheHostWithTheSameMessage_WhenTheServerFeatureLacksTheInternalPort()
    {
        var server = new FakeServer("http://[::]:5000");
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        var logger = new CollectingLogger();
        int? exitCode = null;

        InternalListenerPolicy.StopUnlessBound(server, null, lifetime, logger, code => exitCode = code);

        exitCode.Should().Be(1, "a stop for a missing listener is a failure, not a clean exit");
        lifetime.Received(1).StopApplication();
        logger.Errors.Should().ContainSingle().Which.Should().Contain("Services:InternalPort").And.Contain("5001")
            .And.Contain("http://[::]:5000");
    }

    [Fact]
    public void StopUnlessBound_ShouldLeaveTheHostRunning_WhenTheServerFeatureListsBothPorts()
    {
        var server = new FakeServer("http://[::]:5000", "http://[::]:5001");
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        var logger = new CollectingLogger();
        int? exitCode = null;

        InternalListenerPolicy.StopUnlessBound(server, null, lifetime, logger, code => exitCode = code);

        exitCode.Should().BeNull();
        lifetime.DidNotReceive().StopApplication();
        logger.Errors.Should().BeEmpty();
    }

    private sealed class FakeServer : IServer
    {
        public FakeServer(params string[] addresses)
        {
            var feature = new ServerAddressesFeature();
            foreach (var address in addresses)
                feature.Addresses.Add(address);
            Features.Set<IServerAddressesFeature>(feature);
        }

        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    private sealed class CollectingLogger : ILogger
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Errors.Add(formatter(state, exception));
        }
    }
}

/// <summary>
/// The real Api host in Production, over a Testcontainers PostgreSQL (the production check runs after migrations),
/// stops at start when its addresses bind only the public port.
/// </summary>
public sealed class InternalListenerPolicyHostTests : IClassFixture<Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer>
{
    private readonly Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer _postgres;

    public InternalListenerPolicyHostTests(Routing.SkillCatalogDurabilityLiveDbTests.PostgresContainer postgres) => _postgres = postgres;

    [Fact]
    public async Task ProductionHost_ShouldStopAtStartNamingTheInternalPort_WhenUrlsBindOnlyThePublicPort()
    {
        var connectionString = await _postgres.CreateDatabaseAsync();
        using var baseFactory = new WebApplicationFactory<Program>();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            TestHostKeyDirectory.UseOwnKeyDirectory(builder);
            builder.UseSetting("urls", "http://+:5000");
            builder.UseSetting("Services:ServiceKey", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
        });

        var start = () => factory.CreateClient();

        start.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Production configuration errors")
            .And.Contain("Services:InternalPort")
            .And.Contain("5001")
            .And.Contain("http://+:5000");
    }

    [Fact]
    public async Task DevelopmentHost_ShouldStart_WhenUrlsBindOnlyThePublicPort()
    {
        var connectionString = await _postgres.CreateDatabaseAsync();
        // The derived factory is disposed with its parent; disposing both stops the started host twice.
        using var baseFactory = new WebApplicationFactory<Program>();
        var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            TestHostKeyDirectory.UseOwnKeyDirectory(builder);
            builder.UseSetting("urls", "http://+:5000");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            // The production check runs in Program.cs before any hosted service starts, so the Api's own background
            // services add nothing here; without them the host's stop is not raced by the entry point's own stop
            // (a Pro engine's StopAsync throws when called twice). The web host service stays, so the server starts.
            builder.ConfigureTestServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IHostedService)
                             && d.ImplementationType?.Namespace?.StartsWith("Microsoft.", StringComparison.Ordinal) != true).ToList())
                    services.Remove(d);
            });
        });

        var start = () => factory.CreateClient().Dispose();

        start.Should().NotThrow();
    }
}
