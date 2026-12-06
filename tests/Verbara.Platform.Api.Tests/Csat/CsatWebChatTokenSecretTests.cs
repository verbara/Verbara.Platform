using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Verbara.Platform.Api.Dtos;
using Verbara.Platform.Api.Serialization;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Channels.WebChat;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// Spec csat "Webchat CSAT token secret" (csat-reaches-the-customer, design D-token-secret): webchat survey tokens are
/// signed and checked only with <c>Csat:WebChatTokenSecret</c> of at least 32 bytes, read at first use; no key is
/// derived from another value.
/// </summary>
public sealed class CsatWebChatTokenSecretTests : IDisposable
{
    private const string WebChatCapturePath = "/api/v1/csat/responses/webchat";
    private const string LicensePath = "/etc/verbara/license.lic";
    private const string SecretSetting = "Csat:WebChatTokenSecret";
    private const string ConfiguredSecret = "csat-webchat-secret-0123456789abcdef";

    // The claims of _examples.tokenPayload of fixtures/csat-response-capture.v2.json, with iat the current time (the
    // fixture's iat is past the 7-day TTL, so a token carrying it would be refused for that reason alone).
    private const string FixtureTenant = "ten-42";
    private const string FixtureSurvey = "srv-csat-v1";
    private const string FixtureQueue = "support-tier1";
    private const string FixtureConversation = "conv-8f2a1c4e";

    private const string ShortSecret = "csat-webchat-secret-0123456789a"; // 31 bytes

    private readonly AuthenticatedPlatformApiFactory _factory = new() { CaptureLogs = true };

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task PostWebChat_ShouldAnswer401AndStoreNothing_WhenTokenIsSignedWithTheLicencePathKeyAndNoSecretIsSet()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Licensing:FilePath", LicensePath));

        await AssertLicencePathKeyRefusedAsync(factory);
    }

    [Fact]
    public async Task PostWebChat_ShouldAnswer401AndStoreNothing_WhenTokenIsSignedWithTheLicencePathKeyAndASecretIsSet()
    {
        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Licensing:FilePath", LicensePath);
            b.UseSetting(SecretSetting, ConfiguredSecret);
        });

        await AssertLicencePathKeyRefusedAsync(factory);
    }

    [Fact]
    public async Task Host_ShouldStartRefuseCapturesAndWarnOnce_WhenSecretIsUnset()
    {
        using var factory = _factory.WithWebHostBuilder(_ => { });
        using var client = factory.CreateClient();

        // Started, and the secret not read at start: no warning yet.
        SecretWarnings().Should().BeEmpty();

        factory.Services.GetRequiredService<ICsatWebChatTokenSigner>()
            .Mint(FixturePayload(DateTimeOffset.UtcNow)).Should().BeNull();
        for (var i = 0; i < 2; i++)
        {
            using var response = await client.PostAsJsonAsync(
                WebChatCapturePath, FixtureBody(Sign(Encoding.UTF8.GetBytes(ConfiguredSecret), DateTimeOffset.UtcNow)),
                ApiJsonContext.Default.CsatResponseRequest);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        (await StoredRowsAsync(factory)).Should().BeEmpty();

        // A webchat conversation on a CSAT queue at 100 %, closed by its agent: Pro's webchat adapter calls the seam,
        // nothing is recorded, and the visitor's csat_context_request answers _examples.none (task 2.6 closed the arm).
        var (session, socket) = await CloseSolicitAndConnectAsync(factory, client);
        using (socket)
        {
            (await factory.Services.GetRequiredService<ICsatWebChatSolicitationStore>()
                .FindPendingAsync(session.TenantId, session.CustomerAddress.Address, DateTimeOffset.UtcNow, CancellationToken.None))
                .Should().BeNull("no solicitation is recorded without the secret");
            await socket.SendAsync(
                JsonSerializer.SerializeToUtf8Bytes(
                    new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null), WebChatJsonContext.Default.WebChatClientMessage),
                WebSocketMessageType.Text, true, CancellationToken.None);
            var buffer = new byte[4096];
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var frame = await socket.ReceiveAsync(buffer, wait.Token);
            JsonNode.DeepEquals(
                    JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, frame.Count)),
                    CsatWebChatSolicitationTests.Fixture("csat-webchat-context.v1.json")["_examples"]!["none"])
                .Should().BeTrue(Encoding.UTF8.GetString(buffer, 0, frame.Count));
        }

        SecretWarnings().Should().ContainSingle()
            .Which.Message.Should().Contain(SecretSetting).And.Contain("is not set");
    }

    /// <summary>
    /// A visitor session through the route, its conversation closed on a CSAT queue at 100 % with an active CSAT survey,
    /// the seam called as Pro's webchat adapter calls it, and the visitor's socket attached (its <c>connected</c> read).
    /// </summary>
    private static async Task<(WebChatSession Session, WebSocket Socket)> CloseSolicitAndConnectAsync(
        WebApplicationFactory<Program> factory, HttpClient client)
    {
        var services = factory.Services;
        var tenant = new TenantId(AuthenticatedPlatformApiFactory.TestTenantId);
        AuthenticatedPlatformApiFactory.SeedWebChatChannel(services, tenant.Value);
        var queueId = EntityId.New();
        await services.GetRequiredService<IQueueStore>().SaveAsync(new Queue
        {
            QueueId = queueId, TenantId = tenant, Name = FixtureQueue,
            Csat = new CsatConfig(true, "webchat", null, 100), CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        await services.GetRequiredService<ISurveyStore>().SaveAsync(new Survey
        {
            SurveyId = EntityId.From(FixtureSurvey), TenantId = tenant, Name = "CSAT", Type = SurveyType.Csat, Questions = [],
        }, CancellationToken.None);

        using var created = await client.PostAsJsonAsync("/api/v1/webchat/sessions", new { tenantId = tenant.Value });
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
        using var body = System.Text.Json.JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var session = (await services.GetRequiredService<WebChatSessionManager>()
            .GetSessionAsync(body.RootElement.GetProperty("sessionId").GetString()!))!;

        var conversations = services.GetRequiredService<IConversationStore>();
        var conversation = (await conversations.GetByIdAsync(tenant, session.ConversationId, CancellationToken.None))!;
        conversation.State = ConversationState.Closed;
        conversation.Owner = ConversationOwner.ForAgent(EntityId.From("agent-csat"));
        conversation.QueueId = queueId;
        await conversations.SaveAsync(conversation, CancellationToken.None);
        await services.GetRequiredService<Verbara.Sdk.Pro.CsatRunner.Contracts.ICsatConversationSignal>()
            .SendSystemMessageAsync(tenant.Value, session.ConversationId.Value, "csat_requested", CancellationToken.None);

        var socket = await factory.Server.CreateWebSocketClient()
            .ConnectAsync(new Uri($"ws://localhost/ws/webchat/{session.SessionId}"), CancellationToken.None);
        var connected = new byte[1024];
        (await socket.ReceiveAsync(connected, CancellationToken.None)).MessageType.Should().Be(WebSocketMessageType.Text);
        return (session, socket);
    }

    [Fact]
    public async Task Host_ShouldMintNothingRefuseCapturesAndWarnOnce_WhenSecretIsShorterThan32Bytes()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting(SecretSetting, ShortSecret));
        using var client = factory.CreateClient();

        factory.Services.GetRequiredService<ICsatWebChatTokenSigner>()
            .Mint(FixturePayload(DateTimeOffset.UtcNow)).Should().BeNull();
        using var response = await client.PostAsJsonAsync(
            WebChatCapturePath, FixtureBody(Sign(Encoding.UTF8.GetBytes(ShortSecret), DateTimeOffset.UtcNow)),
            ApiJsonContext.Default.CsatResponseRequest);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await StoredRowsAsync(factory)).Should().BeEmpty();
        SecretWarnings().Should().ContainSingle()
            .Which.Message.Should().Contain(SecretSetting).And.Contain("shorter than 32 bytes");
    }

    [Fact]
    public async Task PostWebChat_ShouldPersistOneResponseOnReplicaB_WhenReplicaAMintedTheTokenWithTheSameSecret()
    {
        using var replicaA = new AuthenticatedPlatformApiFactory();
        using var replicaB = new AuthenticatedPlatformApiFactory();
        using var configuredA = replicaA.WithWebHostBuilder(b => b.UseSetting(SecretSetting, ConfiguredSecret));
        using var configuredB = replicaB.WithWebHostBuilder(b => b.UseSetting(SecretSetting, ConfiguredSecret));

        var token = configuredA.Services.GetRequiredService<ICsatWebChatTokenSigner>()
            .Mint(FixturePayload(DateTimeOffset.UtcNow));
        token.Should().NotBeNull();

        using var client = configuredB.CreateClient();
        using var response = await client.PostAsJsonAsync(
            WebChatCapturePath, FixtureBody(token!), ApiJsonContext.Default.CsatResponseRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredRowsAsync(configuredB)).Should().ContainSingle();
        (await StoredRowsAsync(configuredA)).Should().BeEmpty();
    }

    [Fact]
    public void Mint_ShouldProduceATokenTheVerifierAccepts_WhenSecretIs32BytesOrMore()
    {
        var tokens = new DeferredCsatWebChatTokens(SecretOf(ConfiguredSecret));
        var now = DateTimeOffset.UtcNow;

        var verified = tokens.Verify(tokens.Mint(FixturePayload(now)), now);

        verified.Should().NotBeNull();
        verified!.TenantId.Should().Be(FixtureTenant);
        verified.SurveyId.Should().Be(FixtureSurvey);
        verified.QueueName.Should().Be(FixtureQueue);
        verified.Channel.Should().Be("webchat");
    }

    [Fact]
    public void Verify_ShouldRefuseATokenSignedWithAnotherKey_WhenSecretIsConfigured()
    {
        var tokens = new DeferredCsatWebChatTokens(SecretOf(ConfiguredSecret));
        var other = new DeferredCsatWebChatTokens(SecretOf(ConfiguredSecret + "-other"));
        var now = DateTimeOffset.UtcNow;

        tokens.Verify(other.Mint(FixturePayload(now)), now).Should().BeNull();
    }

    // The solicitation adapter records nothing while the secret is unset or short: task 2.6 replaced its send with the
    // recorded solicitation, so that case lives in CsatWebChatSolicitationTests.SendSystemMessageAsync_ShouldRecordNothing_WhenTheSecretIsUnsetOrShort.

    [Fact]
    public void Key_ShouldBeReadAtFirstUseAndWarnOnce_WhenSecretIsUnset()
    {
        var logger = new CountingLogger();
        var secret = new CsatWebChatTokenSecret(Configuration(null), logger);

        logger.Warnings.Should().Be(0);
        secret.Key.Should().BeNull();
        secret.Key.Should().BeNull();
        logger.Warnings.Should().Be(1);
    }

    private IReadOnlyList<Logging.CapturedLogRecord> SecretWarnings() =>
        [.. _factory.CapturedLogs.RecordsContaining(SecretSetting).Where(r => r.Level == LogLevel.Warning)];

    internal static CsatWebChatTokenSecret SecretOf(string? value) =>
        new(Configuration(value), NullLogger<CsatWebChatTokenSecret>.Instance);

    private static IConfiguration Configuration(string? value) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SecretSetting] = value })
            .Build();

    private static CsatWebChatTokenPayload FixturePayload(DateTimeOffset issuedAt) => new()
    {
        TenantId = FixtureTenant,
        SurveyId = FixtureSurvey,
        QueueName = FixtureQueue,
        Channel = "webchat",
        ConversationId = FixtureConversation,
        IssuedAtUnixSeconds = issuedAt.ToUnixTimeSeconds(),
    };

    private sealed class CountingLogger : ILogger<CsatWebChatTokenSecret>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings++;
        }
    }

    private static async Task AssertLicencePathKeyRefusedAsync(WebApplicationFactory<Program> factory)
    {
        var licencePathKey = SHA256.HashData(Encoding.UTF8.GetBytes("verbara.csat.webchat.token:" + LicensePath));
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            WebChatCapturePath, FixtureBody(Sign(licencePathKey, DateTimeOffset.UtcNow)),
            ApiJsonContext.Default.CsatResponseRequest);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await StoredRowsAsync(factory)).Should().BeEmpty();
    }

    internal static string Sign(byte[] key, DateTimeOffset issuedAt)
    {
        var payloadJson =
            $"{{\"tid\":\"{FixtureTenant}\",\"svi\":\"{FixtureSurvey}\",\"q\":\"{FixtureQueue}\",\"ch\":\"webchat\"," +
            $"\"cid\":\"{FixtureConversation}\",\"iat\":{issuedAt.ToUnixTimeSeconds()}}}";
        var signedPrefix = "v1." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payloadJson));
        var signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(signedPrefix));
        return signedPrefix + "." + Base64Url.EncodeToString(signature);
    }

    internal static CsatResponseRequest FixtureBody(string token) => new(
        ResponseToken: token,
        SurveyId: FixtureSurvey,
        QuestionId: "csat-rating-v1",
        Channel: "webchat",
        QueueName: FixtureQueue,
        Rating: 5,
        Comment: "Fast and friendly, thanks!",
        CapturedAt: DateTimeOffset.Parse("2026-07-07T09:15:00Z", System.Globalization.CultureInfo.InvariantCulture),
        ConversationId: FixtureConversation);

    internal static async Task<IReadOnlyList<SurveyResponse>> StoredRowsAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ISurveyResponseStore>();
        return await store.GetByConversationAsync(
            new TenantId(FixtureTenant), EntityId.From(FixtureConversation), CancellationToken.None);
    }
}
