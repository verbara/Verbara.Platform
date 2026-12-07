using System.Net;
using System.Net.Http.Json;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.OutboundTrunk;

namespace Verbara.Platform.Api.Tests.Voice;

/// <summary>
/// csat-reaches-the-customer task 2.1 (a) (spec csat "Voice survey is not reachable from the agent transfer route";
/// audit round 06, P3 on the numeric kind): <c>POST /api/v1/conversations/{id}/voice-transfer</c> accepts a
/// <c>kind</c> only by the name of a transfer kind an agent may use (<c>queue</c>, <c>agent</c>, <c>external</c>,
/// any letter case). Every other value, <c>SurveyIvr</c> and every numeric string (<c>"0"</c> included, which
/// <c>Enum.TryParse</c> used to read as <c>Queue</c>) included, answers 400 <c>invalid-kind</c> before the call
/// control service runs, so no AMI command is emitted. The call control service is a counting substitute.
/// </summary>
public sealed class VoiceTransferKindTests : IClassFixture<VoiceEndpointsTrunkNotDialableTests.Factory>
{
    private const string InvalidKindBody = """{"accepted":false,"error":"invalid-kind","trunkId":null}""";

    private readonly VoiceEndpointsTrunkNotDialableTests.Factory _factory;

    public VoiceTransferKindTests(VoiceEndpointsTrunkNotDialableTests.Factory factory)
    {
        _factory = factory;
        _factory.Reset();
    }

    private async Task<HttpResponseMessage> TransferAsync(string kind, string target)
    {
        var conversationId = _factory.SeedOwnedCall();
        using var client = _factory.CreateSupervisorClient();
        return await client.PostAsJsonAsync(
            $"/api/v1/conversations/{conversationId}/voice-transfer", new { kind, target });
    }

    [Theory]
    [InlineData("SurveyIvr", "srv-csat-v1")]
    [InlineData("surveyivr", "srv-csat-v1")]
    [InlineData("3", "x")]
    [InlineData("0", "x")]
    [InlineData("1", "x")]
    [InlineData("2", "x")]
    [InlineData("-1", "x")]
    [InlineData("Queue,Agent", "x")]
    [InlineData(" queue", "x")]
    public async Task BlindTransfer_ShouldAnswer400InvalidKindAndEmitNoCommand_WhenTheKindIsNotAnAgentTransferName(
        string kind, string target)
    {
        var response = await TransferAsync(kind, target);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "kind {0}", kind);
        (await response.Content.ReadAsStringAsync()).Should().Be(InvalidKindBody, "kind {0}", kind);
        _factory.CallControl.Calls.Should().Be(0, "kind {0} must not reach call control", kind);
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("Queue")]
    [InlineData("agent")]
    [InlineData("AGENT")]
    [InlineData("external")]
    public async Task BlindTransfer_ShouldReachCallControl_WhenTheKindIsAnAgentTransferName(string kind)
    {
        _factory.CallControl.Outcome = new VoiceTransferOutcome(true, null);

        var response = await TransferAsync(kind, "+15559998888");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "kind {0}", kind);
        _factory.CallControl.Calls.Should().Be(1, "kind {0}", kind);
    }
}
