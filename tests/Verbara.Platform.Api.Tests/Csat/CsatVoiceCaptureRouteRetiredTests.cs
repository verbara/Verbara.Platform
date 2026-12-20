using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 2.8 (owner ruling 0.10): the voice capture route of csat-completion is retired. Spec
/// csat "Voice survey is not reachable from the agent transfer route", scenario "The retired voice capture route is
/// gone": a body the former <c>POST /api/v1/csat/responses/voice</c> accepted (channel <c>voice</c>, a voice token
/// signed with the configured secret in the old <c>v1.{payload}.{sig}</c> scheme) is answered 404 or 405, persists no
/// <see cref="SurveyResponse"/> and writes no <c>csat</c> audit row. The rating of a voice survey now reaches the store
/// only in process, through <c>CsatVoiceCaptureSinkAdapter</c>.
/// </summary>
public sealed class CsatVoiceCaptureRouteRetiredTests : IDisposable
{
    private const string RetiredPath = "/api/v1/csat/responses/voice";
    private const string Secret = "csat-webchat-secret-0123456789abcdef";

    private readonly AuthenticatedPlatformApiFactory _factory = new();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();

    public void Dispose() => _factory.Dispose();

    private static JsonNode Fixture() => CsatWebChatSolicitationTests.Fixture("csat-response-capture.v2.json");

    private static string FixtureTenant => Fixture()["_examples"]!["tokenPayload"]!["tid"]!.GetValue<string>();

    private static string FixtureConversation => Fixture()["conversationId"]!.GetValue<string>();

    /// <summary>A voice token the former route verified: the fixture's claims with <c>ch</c> voice and <c>iat</c> now.</summary>
    private static string VoiceToken()
    {
        var claims = Fixture()["_examples"]!["tokenPayload"]!.DeepClone().AsObject();
        claims["ch"] = "voice";
        claims["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signedPrefix = "v1." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(signedPrefix));
        return signedPrefix + "." + Base64Url.EncodeToString(signature);
    }

    /// <summary>The fixture's capture body as the former voice route accepted it.</summary>
    private static JsonObject VoiceBody()
    {
        var body = Fixture().AsObject();
        body.Remove("_comment");
        body.Remove("_examples");
        body["channel"] = "voice";
        body["comment"] = null;
        body["responseToken"] = VoiceToken();
        return body;
    }

    private WebApplicationFactory<Program> Host() => _factory.WithWebHostBuilder(b => b
        .UseSetting("Csat:WebChatTokenSecret", Secret)
        .ConfigureServices(services =>
        {
            foreach (var d in services.Where(d => d.ServiceType == typeof(IAuditService)).ToList())
                services.Remove(d);
            services.AddSingleton(_audit);
        }));

    [Fact]
    public async Task PostVoice_ShouldAnswer404Or405AndStoreAndAuditNothing_WhenTheBodyIsOneTheRetiredRouteAccepted()
    {
        using var host = Host();
        using var client = host.CreateClient();

        using var content = new StringContent(VoiceBody().ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(RetiredPath, content);

        response.StatusCode.Should().BeOneOf(
            [HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed], "the voice capture route is retired");
        using var scope = host.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<ISurveyResponseStore>().GetByConversationAsync(
            new TenantId(FixtureTenant), EntityId.From(FixtureConversation), CancellationToken.None);
        rows.Should().BeEmpty("no SurveyResponse is persisted");
        _audit.ReceivedCalls().Count(c =>
                c.GetMethodInfo().Name == nameof(IAuditService.RecordAsync) && Equals(c.GetArguments()[1], "csat"))
            .Should().Be(0, "no csat audit row is written");
    }
    [Fact]
    public async Task OpenApiDocument_ShouldListNoVoiceCaptureOperation_WhenTheDocumentIsEmitted()
    {
        await using var factory = new OpenApiCaptureFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/openapi/v1.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var paths = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["paths"]!.AsObject();

        paths.Select(p => p.Key).Should().Contain("/api/v{version}/csat/responses/webchat", "the webchat capture stays")
            .And.NotContain("/api/v{version}/csat/responses/voice", "the voice capture route is retired");
    }

    /// <summary>The host with the OpenAPI document on, as CI's runtime capture runs it (in-memory stores).</summary>
    private sealed class OpenApiCaptureFactory : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            TestHostKeyDirectory.UseOwnKeyDirectory(builder);
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platform:OpenApi:Enabled"] = "true",
            }));
            builder.ConfigureServices(services =>
            {
                AuthenticatedPlatformApiFactory.StubVerbaraHostedServices(services);
                services.AddAllProFeaturesLicensed();
                if (!services.Any(d => d.ServiceType == typeof(byte[])))
                    services.AddSingleton<byte[]>([]);
                AuthenticatedPlatformApiFactory.RegisterInMemoryStores(services);
            });
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseSetting("Platform:OpenApi:Enabled", "true");
    }
}
