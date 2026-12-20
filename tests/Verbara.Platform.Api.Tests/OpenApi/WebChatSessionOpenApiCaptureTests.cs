using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Verbara.Platform.Api.Tests.OpenApi;

/// <summary>The emitted OpenAPI document of <c>POST /webchat/sessions</c> carries the identity members of the fixture.</summary>
public sealed class WebChatSessionOpenApiCaptureTests
{
    private sealed class CaptureFactory : WebApplicationFactory<Program>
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

    [Fact]
    public async Task SessionSchemas_ShouldDeclareTheIdentityMembers_WhenTheDocumentIsEmitted()
    {
        await using var factory = new CaptureFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var schemas = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["components"]!["schemas"]!;
        var request = schemas["CreateSessionRequest"]!["properties"]!.AsObject().Select(kv => kv.Key);
        request.Should().Contain(["tenantId", "visitorId", "visitorName", "visitorEmail", "pageContext", "identityToken"]);
        var responseSchema = schemas["CreateSessionResponse"]!;
        responseSchema["properties"]!.AsObject().Select(kv => kv.Key)
            .Should().Contain(["sessionId", "wsUrl", "visitorAddress", "contactId", "conversationId", "identityLevel", "identityTokenRefusal"]);
        responseSchema["required"]!.AsArray().Select(n => n!.GetValue<string>())
            .Should().NotContain("identityTokenRefusal", "the member is absent unless a token was refused");
    }

    [Theory]
    [InlineData("CreateSessionRequest", "visitorId", "version-4")]
    [InlineData("CreateSessionRequest", "identityToken", "HS256")]
    [InlineData("CreateSessionResponse", "identityLevel", "Unverified")]
    [InlineData("CreateSessionResponse", "identityTokenRefusal", "identity-token-expired")]
    public async Task SessionMember_ShouldCarryItsDescription_WhenTheDocumentIsEmitted(string schema, string member, string expected)
    {
        await using var factory = new CaptureFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var schemas = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["components"]!["schemas"]!;
        var description = schemas[schema]!["properties"]![member]!["description"]?.GetValue<string>() ?? string.Empty;
        description.Should().Contain(expected);
    }

    [Theory]
    [InlineData("/api/v{version}/webchat/sessions", "post",
        new[] { "visitorId", "identityToken", "identityLevel", "identityTokenRefusal", "WebChat:VisitorIdentity:Level1Enabled" })]
    [InlineData("/api/v{version}/admin/channels/{channel}", "put",
        new[] { "identityTokenSecret", "identityTokenSecretPrevious", "identityTokenSecretReplacedAt", "weak-identity-token-secret", "server-managed-credential-key", "unknown-credential-key" })]
    [InlineData("/api/v{version}/contacts", "post", new[] { "reserved-contact-address" })]
    [InlineData("/api/v{version}/contacts/{id}", "put", new[] { "reserved-contact-address" })]
    public async Task Operation_ShouldDescribeTheIdentityNames_WhenTheDocumentIsEmitted(string route, string verb, string[] names)
    {
        await using var factory = new CaptureFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await response.Content.ReadAsStringAsync();
        var description = JsonNode.Parse(text)!["paths"]![route]![verb]!["description"]?.GetValue<string>() ?? string.Empty;
        description.Should().ContainAll(names);
    }
}
