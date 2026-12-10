using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Verbara.Platform.Core;
using Verbara.Platform.Surveys;
using static Verbara.Platform.Api.Tests.ServiceRoutes.InternalPortRequests;

namespace Verbara.Platform.Api.Tests.ServiceRoutes;

/// <summary>
/// service-routes-listen-inside, design D11 and task 1.7: the tenant a CSAT email rating is stored under, by the
/// address the mail service calls. The mail service sends the dispatch's tenant only in <c>X-Tenant-Id</c>, and the Api
/// reads a tenant from a dotted Host's first label before that header, so only a single-label caller address keeps
/// the rating in its tenant. The single-label cases are regression pins (they hold today and must keep holding behind
/// the fence); the dotted control records today's misfiling, which is why the caller-routing guard refuses a dotted
/// caller host. It is not a behaviour this change promises.
/// </summary>
public sealed class CapturedRatingTenantTests
{
    private const string Tenant = AuthenticatedPlatformApiFactory.TestTenantId;
    private const string ConversationId = "conv-tenant-by-host";

    private static string CaptureBody() =>
        $$"""{"responseToken":"","surveyId":"srv-csat-v1","questionId":"{{SurveyQuestionIds.CsatRating}}","channel":"email","queueName":"support-tier1","rating":5,"comment":null,"capturedAt":"2026-12-10T10:00:00Z","conversationId":"{{ConversationId}}"}""";

    private static async Task<int> RatingsUnderAsync(ServiceRouteFenceApiFactory factory, string tenant)
    {
        using var scope = factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<ISurveyResponseStore>()
            .GetByConversationAsync(new TenantId(tenant), EntityId.From(ConversationId), CancellationToken.None);
        return rows.Count;
    }

    private static async Task<PortResponse> CaptureAsync(ServiceRouteFenceApiFactory factory, string host)
    {
        var headers = new Dictionary<string, string>
        {
            ["X-Service-Key"] = ServiceRouteFenceApiFactory.DefaultServiceKey,
            ["X-Tenant-Id"] = Tenant,
            ["Host"] = host,
        };
        return await SendAsync(factory.Server, InternalPort, HttpMethod.Post, "/api/v1/csat/responses/email", headers,
            CaptureBody());
    }

    [Theory]
    [InlineData("platform-api-internal:5001")]
    [InlineData("platform-api:5001")]
    public async Task CsatEmailCapture_ShouldStoreTheRatingUnderTheHeaderTenant_WhenTheCallerAddressIsSingleLabel(string host)
    {
        using var factory = new ServiceRouteFenceApiFactory();

        var response = await CaptureAsync(factory, host);

        response.StatusCode.Should().Be(HttpStatusCode.OK, response.Body);
        (await RatingsUnderAsync(factory, Tenant)).Should().Be(1);
        (await RatingsUnderAsync(factory, "platform-api-internal")).Should().Be(0);
    }

    [Fact]
    public async Task CsatEmailCapture_ShouldFileTheRatingUnderTheHostsFirstLabel_WhenTheCallerAddressIsDotted()
    {
        using var factory = new ServiceRouteFenceApiFactory();

        var response = await CaptureAsync(factory, "platform-api-internal.ns.svc.cluster.local:5001");

        // Today's behaviour, recorded so the test can see a misfiling: the Host's first label wins over X-Tenant-Id.
        response.StatusCode.Should().Be(HttpStatusCode.OK, response.Body);
        (await RatingsUnderAsync(factory, "platform-api-internal")).Should().Be(1);
        (await RatingsUnderAsync(factory, Tenant)).Should().Be(0);
    }
}
