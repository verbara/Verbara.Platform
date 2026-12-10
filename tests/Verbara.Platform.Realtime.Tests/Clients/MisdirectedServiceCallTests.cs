using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Verbara.Platform.Realtime.Clients;
using Verbara.Sdk.Pro.Push.SignalR.Authz;

namespace Verbara.Platform.Realtime.Tests.Clients;

/// <summary>
/// service-routes-listen-inside (design D9, task 1.5): the Api answers 421 to a service route that did not arrive on
/// its internal port. A Realtime whose <c>Services:PlatformApi:BaseUrl</c> points at the public port gets it on every
/// call, so each of its three service clients logs one error that names the setting and the internal port. Otherwise
/// each keeps today's non-success behaviour: the agent lookup is not cached as an unknown agent, the access check is
/// <see cref="UserAccessVerdict.Unavailable"/>, and the hub audit entry is dropped after the log line.
/// </summary>
public sealed class MisdirectedServiceCallTests
{
    private const string Setting = "Services:PlatformApi:BaseUrl";
    private const string InternalPort = "5001";

    [Fact]
    public async Task GetTenantIdAsync_ShouldLogOneErrorNamingTheSettingAndTheInternalPort_WhenTheApiAnswers421()
    {
        var logger = new CapturingLogger<AgentTenantResolverClient>();
        var client = new AgentTenantResolverClient(
            Factory(new SequenceHandler(HttpStatusCode.MisdirectedRequest)), new MemoryCache(new MemoryCacheOptions()), logger);

        var tenant = await client.GetTenantIdAsync("agent-1");

        tenant.Should().BeNull();
        logger.ErrorsNaming(Setting, InternalPort).Should().ContainSingle();
    }

    [Fact]
    public async Task GetTenantIdAsync_ShouldNotCacheTheMiss_WhenTheApiAnswers421AndThen200()
    {
        var handler = new SequenceHandler(HttpStatusCode.MisdirectedRequest, HttpStatusCode.OK);
        var client = new AgentTenantResolverClient(
            Factory(handler), new MemoryCache(new MemoryCacheOptions()), new CapturingLogger<AgentTenantResolverClient>());

        var first = await client.GetTenantIdAsync("agent-1");
        var second = await client.GetTenantIdAsync("agent-1");

        first.Should().BeNull();
        second.Should().Be("acme", "a 421 is a wrong address, not an unknown agent, so the miss is not cached");
    }

    [Fact]
    public async Task CheckAsync_ShouldReturnUnavailableAndLogOneErrorNamingTheSetting_WhenTheApiAnswers421()
    {
        var logger = new CapturingLogger<UserAccessStatusClient>();
        var client = new UserAccessStatusClient(Factory(new SequenceHandler(HttpStatusCode.MisdirectedRequest)), logger);

        var verdict = await client.CheckAsync("acme", "alice", CancellationToken.None);

        verdict.Should().Be(UserAccessVerdict.Unavailable);
        logger.ErrorsNaming(Setting, InternalPort).Should().ContainSingle();
    }

    [Fact]
    public async Task WriteAsync_ShouldLogOneErrorNamingTheSettingAndTheInternalPort_WhenTheApiAnswers421()
    {
        var logger = new CapturingLogger<HubAuditSinkClient>();
        var client = new HubAuditSinkClient(
            Factory(new SequenceHandler(HttpStatusCode.MisdirectedRequest)), TimeProvider.System, logger);

        await client.WriteAsync(new HubAuditEntry
        {
            Action = "hub.connect.denied",
            ActorTenantId = "acme",
            ActorId = "alice",
            TargetId = "agent-1",
        });

        logger.ErrorsNaming(Setting, InternalPort).Should().ContainSingle();
    }

    private static IHttpClientFactory Factory(HttpMessageHandler handler)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://platform-api:5000/"),
        });
        return factory;
    }

    /// <summary>Answers each request with the next status in order (the last one repeats); a 200 carries a tenant.</summary>
    private sealed class SequenceHandler(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        private int _next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var status = statuses[Math.Min(_next++, statuses.Length - 1)];
            var body = status == HttpStatusCode.OK
                ? """{"AgentId":"agent-1","TenantId":"acme","ResolvedAt":"2026-12-10T10:00:00Z"}"""
                : """{"title":"Service routes answer only on the Api's internal port","status":421}""";
            return Task.FromResult(Respond(status, body));
        }

        // The response goes to the HttpClient, which owns and disposes it.
        private static HttpResponseMessage Respond(HttpStatusCode status, string body) => new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Message)> _records = [];

        public IReadOnlyList<string> ErrorsNaming(params string[] values) =>
            [.. _records.Where(r => r.Level >= LogLevel.Error
                && values.All(v => r.Message.Contains(v, StringComparison.Ordinal))).Select(r => r.Message)];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _records.Add((logLevel, formatter(state, exception)));
    }
}
