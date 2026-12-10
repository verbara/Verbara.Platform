using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Core;
using Verbara.Platform.Surveys;
using static Verbara.Platform.Api.Tests.ServiceRoutes.InternalPortRequests;

namespace Verbara.Platform.Api.Tests.ServiceRoutes;

/// <summary>
/// service-routes-listen-inside, spec "Service routes answer only on the internal port" (task 1.1): a service route is
/// served only on a connection whose local port is the Api's internal port (5001), judged by
/// <c>Connection.LocalPort</c> and never by the Host header or a forwarding header; on any other port it answers 421
/// before the licence gate, tenant resolution and the service-key check, and no handler runs. Every other route
/// answers the same on both ports. Requests go through <see cref="InternalPortRequests.SendAsync"/> (design D12).
/// </summary>
public sealed class ServiceRouteFenceTests
{
    private const string Tenant = AuthenticatedPlatformApiFactory.TestTenantId;
    private const string ConversationId = "conv-fence-01";

    private static Dictionary<string, string> Key(string key = ServiceRouteFenceApiFactory.DefaultServiceKey) => new()
    {
        ["X-Service-Key"] = key,
        ["X-Tenant-Id"] = Tenant,
    };

    private static string HubAuditBody() =>
        $$"""{"action":"hub.connect.denied","actorTenantId":"{{Tenant}}","actorId":"user-1","targetId":"agent-1","metadata":null,"at":"2026-12-10T10:00:00Z"}""";

    private static string CaptureBody(string channel, int rating = 4) =>
        $$"""{"responseToken":"","surveyId":"srv-csat-v1","questionId":"{{SurveyQuestionIds.CsatRating}}","channel":"{{channel}}","queueName":"support-tier1","rating":{{rating}},"comment":null,"capturedAt":"2026-12-10T10:00:00Z","conversationId":"{{ConversationId}}"}""";

    /// <summary>The five service routes, each as the caller sends it.</summary>
    public static TheoryData<string, string, string?> ServiceRoutes() => new()
    {
        { "GET", $"/api/v1/internal/agent-tenant/{ServiceRouteFenceApiFactory.KnownAgentId}", null },
        { "GET", "/api/v1/internal/user-access/{tenant}/{user}", null },
        { "POST", "/api/v1/internal/hub-audit", HubAuditBody() },
        { "POST", "/api/v1/csat/responses/email", CaptureBody("email") },
        { "POST", "/api/v1/csat/responses/sms", CaptureBody("sms") },
    };

    private static string Resolve(string path, string userId) =>
        path.Replace("{tenant}", Tenant, StringComparison.Ordinal).Replace("{user}", userId, StringComparison.Ordinal);

    private static async Task<int> StoredRatingsAsync(ServiceRouteFenceApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<ISurveyResponseStore>()
            .GetByConversationAsync(new TenantId(Tenant), EntityId.From(ConversationId), CancellationToken.None);
        return rows.Count;
    }

    // ── On the public port: 421, no handler ─────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ServiceRoutes))]
    public async Task ServiceRoute_ShouldAnswer421AndRunNoHandler_WhenSentToThePublicPortWithTheCorrectKey(
        string method, string path, string? body)
    {
        using var factory = new ServiceRouteFenceApiFactory();
        var userId = factory.SeedActiveUser();

        var response = await SendAsync(factory.Server, PublicPort, new HttpMethod(method), Resolve(path, userId), Key(), body);

        response.StatusCode.Should().Be(HttpStatusCode.MisdirectedRequest, response.Body);
        factory.Agents.Lookups.Should().Be(0, "the agent-tenant handler must not run");
        factory.AuditWrites().Should().Be(0, "the hub-audit handler must not run");
        (await StoredRatingsAsync(factory)).Should().Be(0, "the capture handlers must not run");
    }

    // ── On the internal port: as today ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AgentTenant_ShouldAnswer200WithTheTenant_WhenSentToTheInternalPortForAKnownAgent()
    {
        using var factory = new ServiceRouteFenceApiFactory();

        var response = await SendAsync(factory.Server, InternalPort, HttpMethod.Get,
            $"/api/v1/internal/agent-tenant/{ServiceRouteFenceApiFactory.KnownAgentId}", Key());

        response.StatusCode.Should().Be(HttpStatusCode.OK, response.Body);
        response.Body.Should().Contain(Tenant);
    }

    [Fact]
    public async Task UserAccess_ShouldAnswer200Allowed_WhenSentToTheInternalPortForAKnownUser()
    {
        using var factory = new ServiceRouteFenceApiFactory();
        var userId = factory.SeedActiveUser();

        var response = await SendAsync(factory.Server, InternalPort, HttpMethod.Get,
            $"/api/v1/internal/user-access/{Tenant}/{userId}", Key());

        response.StatusCode.Should().Be(HttpStatusCode.OK, response.Body);
        response.Body.Should().Contain(userId).And.ContainEquivalentOf("\"allowed\":true");
    }

    [Fact]
    public async Task HubAudit_ShouldAnswer202AndWriteTheEntry_WhenSentToTheInternalPort()
    {
        using var factory = new ServiceRouteFenceApiFactory();

        var response = await SendAsync(factory.Server, InternalPort, HttpMethod.Post,
            "/api/v1/internal/hub-audit", Key(), HubAuditBody());

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, response.Body);
        factory.AuditWrites().Should().Be(1);
    }

    [Theory]
    [InlineData("email")]
    [InlineData("sms")]
    public async Task CsatCapture_ShouldAnswer200AndStoreTheRating_WhenSentToTheInternalPort(string channel)
    {
        using var factory = new ServiceRouteFenceApiFactory();

        var response = await SendAsync(factory.Server, InternalPort, HttpMethod.Post,
            $"/api/v1/csat/responses/{channel}", Key(), CaptureBody(channel));

        response.StatusCode.Should().Be(HttpStatusCode.OK, response.Body);
        (await StoredRatingsAsync(factory)).Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(ServiceRoutes))]
    public async Task ServiceRoute_ShouldAnswer401_WhenSentToTheInternalPortWithAWrongKey(string method, string path, string? body)
    {
        using var factory = new ServiceRouteFenceApiFactory();
        var userId = factory.SeedActiveUser();

        var response = await SendAsync(factory.Server, InternalPort, new HttpMethod(method), Resolve(path, userId),
            Key("not-the-key"), body);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, response.Body);
    }

    [Theory]
    [MemberData(nameof(ServiceRoutes))]
    public async Task ServiceRoute_ShouldAnswer503_WhenSentToTheInternalPortWithNoKeyConfigured(string method, string path, string? body)
    {
        using var factory = new ServiceRouteFenceApiFactory { ServiceKey = null };
        var userId = factory.SeedActiveUser();

        var response = await SendAsync(factory.Server, InternalPort, new HttpMethod(method), Resolve(path, userId),
            Key(), body);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, response.Body);
    }

    // ── The licence gate answers after the fence ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CsatEmailCapture_ShouldAnswer421OnThePublicPortAnd402OnTheInternalPort_WhenCsatRunnerIsNotLicensed()
    {
        using var factory = new NoCsatLicenseFactory();

        var onPublic = await SendAsync(factory.Server, PublicPort, HttpMethod.Post, "/api/v1/csat/responses/email",
            Key(), CaptureBody("email"));
        var onInternal = await SendAsync(factory.Server, InternalPort, HttpMethod.Post, "/api/v1/csat/responses/email",
            Key(), CaptureBody("email"));

        onPublic.StatusCode.Should().Be(HttpStatusCode.MisdirectedRequest, "the fence answers before the licence gate");
        onInternal.StatusCode.Should().Be(HttpStatusCode.PaymentRequired, "on the internal port the licence gate answers as today");
    }

    // ── Case, version and alias forms ───────────────────────────────────────────────────────────────────────────

    public static TheoryData<string, string, string?> AliasForms() => new()
    {
        { "POST", "/api/V1/Internal/hub-audit", HubAuditBody() },
        // The unversioned alias is rewritten to /api/v1/...; a known agent so the handler answers 200, not its own 404.
        { "GET", $"/api/internal/agent-tenant/{ServiceRouteFenceApiFactory.KnownAgentId}", null },
        { "POST", "/api/v1.0/csat/responses/email", CaptureBody("email") },
        { "POST", "/api/CSAT/responses/sms", CaptureBody("sms") },
    };

    [Theory]
    [MemberData(nameof(AliasForms))]
    public async Task ServiceRoute_ShouldAnswer421_WhenACaseVersionOrAliasFormIsSentToThePublicPort(
        string method, string path, string? body)
    {
        using var factory = new ServiceRouteFenceApiFactory();

        var routed = await SendAsync(factory.Server, InternalPort, new HttpMethod(method), path, Key(), body);
        var onPublic = await SendAsync(factory.Server, PublicPort, new HttpMethod(method), path, Key(), body);

        routed.StatusCode.Should().NotBe(HttpStatusCode.NotFound, "the form must route to a service endpoint for the case to mean anything");
        routed.StatusCode.Should().NotBe(HttpStatusCode.MisdirectedRequest);
        onPublic.StatusCode.Should().Be(HttpStatusCode.MisdirectedRequest, onPublic.Body);
    }

    // ── Host and forwarding headers change nothing ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ServiceRoute_ShouldAnswer421_WhenThePublicPortGetsAHostHeaderNamingTheInternalPort()
    {
        using var factory = new ServiceRouteFenceApiFactory();
        var headers = Key();
        headers["Host"] = "platform-api:5001";

        var response = await SendAsync(factory.Server, PublicPort, HttpMethod.Get,
            $"/api/v1/internal/agent-tenant/{ServiceRouteFenceApiFactory.KnownAgentId}", headers);

        response.StatusCode.Should().Be(HttpStatusCode.MisdirectedRequest, response.Body);
        factory.Agents.Lookups.Should().Be(0);
    }

    [Fact]
    public async Task ServiceRoute_ShouldAnswer421_WhenATrustedProxySendsForwardingHeadersToThePublicPort()
    {
        using var factory = new ServiceRouteFenceApiFactory { TrustedProxies = ["10.0.0.0/8"] };
        var headers = Key();
        headers["X-Forwarded-For"] = "203.0.113.7";
        headers["X-Forwarded-Proto"] = "https";

        var response = await SendAsync(factory.Server, PublicPort, HttpMethod.Get,
            $"/api/v1/internal/agent-tenant/{ServiceRouteFenceApiFactory.KnownAgentId}", headers,
            remoteIp: IPAddress.Parse("10.1.2.3"));

        response.StatusCode.Should().Be(HttpStatusCode.MisdirectedRequest, response.Body);
        factory.Agents.Lookups.Should().Be(0);
    }

    // ── Public routes are unchanged on both ports ───────────────────────────────────────────────────────────────

    public static TheoryData<string, string, string?, bool> PublicRoutes() => new()
    {
        { "GET", "/health", null, false },
        { "POST", "/api/v1/csat/responses/webchat", CaptureBody("webchat"), false },
        { "GET", "/api/v1/admin/users", null, true },
    };

    [Theory]
    [MemberData(nameof(PublicRoutes))]
    public async Task PublicRoute_ShouldAnswerTheSameOnBothPorts_WhenSentToEither(
        string method, string path, string? body, bool authenticated)
    {
        using var factory = new ServiceRouteFenceApiFactory();
        var headers = new Dictionary<string, string> { ["X-Tenant-Id"] = Tenant };
        if (authenticated)
            headers["Authorization"] = $"Bearer {AuthenticatedPlatformApiFactory.TestApiKey}";

        var onPublic = await SendAsync(factory.Server, PublicPort, new HttpMethod(method), path, headers, body);
        var onInternal = await SendAsync(factory.Server, InternalPort, new HttpMethod(method), path, headers, body);

        onPublic.StatusCode.Should().NotBe(HttpStatusCode.MisdirectedRequest);
        onPublic.StatusCode.Should().NotBe(HttpStatusCode.NotFound, "the route must exist for the case to mean anything");
        onInternal.StatusCode.Should().Be(onPublic.StatusCode);
    }
}
