using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Verbara.Platform.Api.Dtos;
using Verbara.Platform.Api.Serialization;
using Verbara.Platform.Audit;
using Verbara.Platform.Core;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 2.7 (design D-one-rating, Platform #703; audit round 1 F1, round 2 F3): the webchat
/// capture accepts only the conversation and the survey its token names, and stores one rating per conversation and
/// survey. Spec csat "Token-signed WebChat CSAT capture wire shape" and "One rating per conversation and survey on
/// webchat and voice", over the body of <c>fixtures/csat-response-capture.v2.json</c>.
/// </summary>
/// <remarks>
/// The fixture's token is a shape example only (placeholder signature, <c>iat</c> past the 7-day TTL), so each test
/// mints its own token for the claims of <c>_examples.tokenPayload</c>, with <c>iat</c> the current time, signed with
/// the host's configured <c>Csat:WebChatTokenSecret</c> in the verifier's <c>v1.{payload}.{sig}</c> scheme.
/// </remarks>
public sealed class CsatWebChatCaptureBindingTests : IDisposable
{
    private const string CapturePath = "/api/v1/csat/responses/webchat";
    private const string Secret = "csat-webchat-secret-0123456789abcdef";

    private readonly AuthenticatedPlatformApiFactory _factory = new();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly ConcurrentQueue<CsatResponseRecordedEvent> _pushes = new();
    private IDisposable? _subscription;

    public void Dispose()
    {
        _subscription?.Dispose();
        _factory.Dispose();
    }

    private static JsonNode Fixture() => CsatWebChatSolicitationTests.Fixture("csat-response-capture.v2.json");

    private static JsonObject Example(string name) => Fixture()["_examples"]![name]!.AsObject();

    private static string FixtureTenant => Example("tokenPayload")["tid"]!.GetValue<string>();

    private static string FixtureConversation => Fixture()["conversationId"]!.GetValue<string>();

    /// <summary>The token for <paramref name="payload"/> with <c>iat</c> now, signed with the configured secret.</summary>
    private static string Mint(JsonObject payload)
    {
        var claims = payload.DeepClone().AsObject();
        claims["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signedPrefix = "v1." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(signedPrefix));
        return signedPrefix + "." + Base64Url.EncodeToString(signature);
    }

    private static string FixtureToken() => Mint(Example("tokenPayload"));

    /// <summary>The fixture's nine body fields (no <c>_comment</c>, no <c>_examples</c>) with the given token.</summary>
    private static JsonObject Body(string token, string? surveyId = null, string? conversationId = null, int? rating = null)
    {
        var body = Fixture().AsObject();
        body.Remove("_comment");
        body.Remove("_examples");
        body["responseToken"] = token;
        if (surveyId is not null) body["surveyId"] = surveyId;
        if (conversationId is not null) body["conversationId"] = conversationId;
        if (rating is not null) body["rating"] = rating.Value;
        return body;
    }

    private WebApplicationFactory<Program> Host()
    {
        var host = _factory.WithWebHostBuilder(b => b
            .UseSetting("Csat:WebChatTokenSecret", Secret)
            .ConfigureServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IAuditService)).ToList())
                    services.Remove(d);
                services.AddSingleton(_audit);
            }));
        _subscription = host.Services.GetRequiredService<PlatformEventBus>().Events.Subscribe(e =>
        {
            if (e is CsatResponseRecordedEvent recorded)
                _pushes.Enqueue(recorded);
        });
        return host;
    }

    private static async Task<HttpStatusCode> PostAsync(HttpClient client, JsonObject body)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(CapturePath, content);
        return response.StatusCode;
    }

    private static async Task<IReadOnlyList<SurveyResponse>> RowsAsync(WebApplicationFactory<Program> host)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISurveyResponseStore>().GetByConversationAsync(
            new TenantId(FixtureTenant), EntityId.From(FixtureConversation), CancellationToken.None);
    }

    private async Task<int> CsatAuditRowsAsync()
    {
        await Task.Yield();
        return _audit.ReceivedCalls().Count(c =>
            c.GetMethodInfo().Name == nameof(IAuditService.RecordAsync) && Equals(c.GetArguments()[1], "csat"));
    }

    [Fact]
    public void FixtureBody_ShouldDeserializeIntoTheNineFieldRequest_WhenReadAsTheCaptureBody()
    {
        var body = Body(FixtureToken());

        var request = JsonSerializer.Deserialize(body.ToJsonString(), ApiJsonContext.Default.CsatResponseRequest);

        request.Should().NotBeNull();
        var written = JsonNode.Parse(JsonSerializer.Serialize(request!, ApiJsonContext.Default.CsatResponseRequest))!.AsObject();
        written.Select(p => p.Key).Should().Equal(body.Select(p => p.Key), "the request has exactly the fixture's nine members");
        foreach (var (name, value) in body.Where(p => p.Key != "capturedAt"))
            JsonNode.DeepEquals(written[name], value).Should().BeTrue("{0} round-trips", name);
        request!.CapturedAt.Should().Be(DateTimeOffset.Parse(
            body["capturedAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task PostWebChat_ShouldAnswer401AndStorePushAndAuditNothing_WhenTheSurveyIdDiffersFromTheSignedOne()
    {
        using var host = Host();
        using var client = host.CreateClient();
        var token = FixtureToken();

        // Control: the fixture's body with a token for its claims is stored once.
        (await PostAsync(client, Body(token))).Should().Be(HttpStatusCode.OK);
        (await RowsAsync(host)).Should().ContainSingle();

        var mismatch = Example("rejectedSurveyMismatch")["surveyId"]!.GetValue<string>();
        (await PostAsync(client, Body(token, surveyId: mismatch))).Should().Be(HttpStatusCode.Unauthorized);

        (await RowsAsync(host)).Should().ContainSingle("a token signed for srv-csat-v1 cannot store a rating for {0}", mismatch);
        _pushes.Should().ContainSingle("only the control publishes OnCsatResponseRecorded");
        (await CsatAuditRowsAsync()).Should().Be(1, "only the control writes a csat audit row");
    }

    [Fact]
    public async Task PostWebChat_ShouldKeepOneRating_WhenTheSameTokenIsPostedWithChangedSurveyIds()
    {
        using var host = Host();
        using var client = host.CreateClient();
        var token = FixtureToken();
        (await PostAsync(client, Body(token))).Should().Be(HttpStatusCode.OK);

        (await PostAsync(client, Body(token, surveyId: "srv-csat-v2"))).Should().Be(HttpStatusCode.Unauthorized);
        (await PostAsync(client, Body(token, surveyId: "srv-csat-v3"))).Should().Be(HttpStatusCode.Unauthorized);

        (await RowsAsync(host)).Should().ContainSingle().Which.SurveyId.Value.Should().Be("srv-csat-v1");
    }

    [Fact]
    public async Task PostWebChat_ShouldAnswer401AndStoreNothing_WhenTheTokenHasNoConversationClaim()
    {
        using var host = Host();
        using var client = host.CreateClient();
        var token = Mint(Example("rejectedTokenWithoutCid")["tokenPayload"]!.AsObject());

        (await PostAsync(client, Body(token))).Should().Be(HttpStatusCode.Unauthorized);

        (await RowsAsync(host)).Should().BeEmpty();
        _pushes.Should().BeEmpty();
        (await CsatAuditRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task PostWebChat_ShouldAnswer401AndStoreNothing_WhenTheConversationDiffersFromTheSignedOne()
    {
        using var host = Host();
        using var client = host.CreateClient();
        var other = Example("rejectedConversationMismatch")["conversationId"]!.GetValue<string>();

        (await PostAsync(client, Body(FixtureToken(), conversationId: other))).Should().Be(HttpStatusCode.Unauthorized);

        using var scope = host.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ISurveyResponseStore>().GetByConversationAsync(
                new TenantId(FixtureTenant), EntityId.From(other), CancellationToken.None))
            .Should().BeEmpty();
        (await RowsAsync(host)).Should().BeEmpty();
        _pushes.Should().BeEmpty();
        (await CsatAuditRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task PostWebChat_ShouldKeepTheFirstRatingAndAnswerAsTheEmailPath_WhenTheVisitorRatesAgain()
    {
        using var host = Host();
        using var client = host.CreateClient();
        var token = FixtureToken();

        (await PostAsync(client, Body(token, rating: 5))).Should().Be(HttpStatusCode.OK);
        using var content = new StringContent(Body(token, rating: 1).ToJsonString(), Encoding.UTF8, "application/json");
        using var second = await client.PostAsync(CapturePath, content);

        second.StatusCode.Should().Be(HttpStatusCode.OK, "a repeated rating answers as the email path does");
        using (var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("totalResponses").GetInt32().Should().Be(0, "nothing is stored a second time");
        (await RowsAsync(host)).Should().ContainSingle().Which.Rating.Should().Be(5);
        _pushes.Should().ContainSingle();
        (await CsatAuditRowsAsync()).Should().Be(1);
    }
}
