using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Audit;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Surveys;
using Verbara.Sdk;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.CsatRunner.Domain;

// CA2012: NSubstitute records ValueTask-returning calls for `.Returns(...)` matching (mock setup, not a real bug).
#pragma warning disable CA2012

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 2.4: the two voice fixtures of the change, copied verbatim into <c>Csat/Fixtures/</c>.
/// <c>csat-voice-survey.v1.json</c> freezes the member names of Pro's <see cref="ICsatVoiceSurvey"/> records (C# property
/// names verbatim) and is matched both ways, then driven through Platform's <see cref="CsatVoiceSurvey"/>;
/// <c>csat-voice-capture-sink.v1.json</c> is the <see cref="CsatCapture"/> Pro hands to Platform's
/// <see cref="CsatVoiceCaptureSinkAdapter"/>, which persists it under the tenant of its conversation (spec "The sink
/// receives the frozen capture") or drops it when no tenant has that conversation.
/// </summary>
public sealed class CsatVoiceSurveyFixtureTests
{
    private static readonly JsonSerializerOptions ByPropertyName = new()
    {
        Converters = { new JsonStringEnumConverter() },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static JsonObject Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Csat", "Fixtures", name)))!.AsObject();

    private static JsonObject Survey => Fixture("csat-voice-survey.v1.json");

    private static IEnumerable<string> Keys(JsonNode? node) => node!.AsObject().Select(p => p.Key);

    private static IEnumerable<string> Properties<T>() => typeof(T).GetProperties().Select(p => p.Name);

    [Fact]
    public void VoiceSurveyFixture_ShouldNameEveryMemberOfProsRecordsAndNoOther_WhenMatchedBothWays()
    {
        var survey = Survey;

        Keys(survey["runRequest"]).Should().BeEquivalentTo(Properties<CsatVoiceSurveyRequest>());
        Keys(survey["runOutcomeRated"]).Should().BeEquivalentTo(Properties<CsatVoiceSurveyOutcome>());
        Keys(survey["runOutcomeTimedOut"]).Should().BeEquivalentTo(Properties<CsatVoiceSurveyOutcome>());
        Keys(survey["release"]).Should().BeEquivalentTo(Properties<CsatVoiceSurveyRelease>());

        survey["runOutcomeRated"].Deserialize<CsatVoiceSurveyOutcome>(ByPropertyName)
            .Should().BeEquivalentTo(new CsatVoiceSurveyOutcome { Status = CsatVoiceSurveyStatus.Rated, Rating = 4 });
        survey["runOutcomeTimedOut"].Deserialize<CsatVoiceSurveyOutcome>(ByPropertyName)
            .Should().BeEquivalentTo(new CsatVoiceSurveyOutcome { Status = CsatVoiceSurveyStatus.TimedOut, Rating = null });
        survey["release"]!["Reason"]!.GetValue<string>().Should().Be(CsatVoiceSurveyReleaseReasons.NotSampled);
    }

    [Fact]
    public async Task RunAsync_ShouldDriveTheFixturesCallerAndReturnTheRatedOutcome_WhenTheCallerPresses4()
    {
        var request = Survey["runRequest"].Deserialize<CsatVoiceSurveyRequest>(ByPropertyName)!;
        var (survey, channels) = Parked(request.CustomerChannel);
        string? playbackId = null;
        channels.PlayAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                playbackId = ci.ArgAt<string?>(5);
                return new ValueTask<AriPlayback>(new AriPlayback());
            });

        var run = survey.RunAsync(request).AsTask();
        survey.OnAriEvent(new Verbara.Sdk.Ari.Events.PlaybackFinishedEvent
        {
            Playback = new AriPlayback { Id = playbackId!, State = "done", TargetUri = "channel:chan-1" },
        });
        survey.OnAriEvent(new Verbara.Sdk.Ari.Events.ChannelDtmfReceivedEvent
        {
            Channel = new AriChannel { Id = "chan-1", Name = request.CustomerChannel }, Digit = "4",
        });

        var outcome = await run;
        var expected = Survey["runOutcomeRated"].Deserialize<CsatVoiceSurveyOutcome>(ByPropertyName);
        outcome.Should().BeEquivalentTo(expected);
        await channels.Received(1).PlayAsync(
            "chan-1", "sound:csat/rate", "es", Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        survey.Dispose();
    }

    [Fact]
    public async Task ReleaseAsync_ShouldHangTheFixturesCallerUp_WhenProReleasesIt()
    {
        var release = Survey["release"].Deserialize<CsatVoiceSurveyRelease>(ByPropertyName)!;
        var (survey, channels) = Parked(release.CustomerChannel);

        await survey.ReleaseAsync(release);

        await channels.Received(1).HangupAsync("chan-1", Arg.Any<CancellationToken>());
        survey.Dispose();
    }

    private static (CsatVoiceSurvey Survey, IAriChannelsResource Channels) Parked(string channelName)
    {
        var channels = Substitute.For<IAriChannelsResource>();
        var client = Substitute.For<IAriClient>();
        client.Channels.Returns(channels);
        var survey = new CsatVoiceSurvey(NullLogger<CsatVoiceSurvey>.Instance);
        survey.Park(client, "chan-1", channelName);
        return (survey, channels);
    }

    // ─── csat-voice-capture-sink.v1.json → CsatVoiceCaptureSinkAdapter ─────────────────────────────────────────────

    private static CsatCapture SinkFixture()
    {
        var node = Fixture("csat-voice-capture-sink.v1.json");
        node.Remove("_comment");
        node.Select(p => p.Key).Should().BeEquivalentTo(
            ["rating", "comment", "channel", "queueName", "conversationId", "surveyId", "questionId", "capturedAt"],
            "the capture carries no responseToken and no tenant");
        return node.Deserialize<CsatCapture>(ByPropertyName)!;
    }

    [Fact]
    public async Task SubmitAsync_ShouldPersistTheFixtureCaptureUnderTheConversationsTenant_WhenTheConversationIsKnown()
    {
        var capture = SinkFixture();
        var tenant = new TenantId("ten-42");
        var conversations = Substitute.For<IConversationStore>();
        conversations.FindByIdAcrossTenantsAsync(EntityId.From("conv-8f2a1c4e"), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Conversation?>(new Conversation
            {
                ConversationId = EntityId.From("conv-8f2a1c4e"),
                TenantId = tenant,
                ContactId = EntityId.From("contact-1"),
                Channel = ChannelType.Voice,
                State = ConversationState.Closed,
                Owner = ConversationOwner.ForQueue(EntityId.From("queue-support")),
                CreatedAt = DateTimeOffset.UtcNow,
            }));
        var store = Substitute.For<ISurveyResponseStore>();
        SurveyResponse? saved = null;
        store.SaveAsync(Arg.Do<SurveyResponse>(r => saved = r), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        var sink = new CsatVoiceCaptureSinkAdapter(conversations, store, new PlatformEventBus(), Substitute.For<IAuditService>());

        await sink.SubmitAsync(capture, CancellationToken.None);

        saved.Should().NotBeNull();
        saved!.TenantId.Should().Be(tenant);
        saved.ConversationId.Value.Should().Be("conv-8f2a1c4e");
        saved.SurveyId.Value.Should().Be("srv-csat-v1");
        saved.Channel.Should().Be("voice");
        saved.QueueName.Should().Be("support-tier1");
        saved.Rating.Should().Be(4);
        saved.Comment.Should().BeNull();
        saved.CapturedAt.Should().Be(DateTimeOffset.Parse("2026-12-03T15:04:05Z", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task SubmitAsync_ShouldPersistNothing_WhenNoTenantHasTheFixturesConversation()
    {
        var conversations = Substitute.For<IConversationStore>();
        conversations.FindByIdAcrossTenantsAsync(Arg.Any<EntityId>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Conversation?>(null));
        var store = Substitute.For<ISurveyResponseStore>();
        var sink = new CsatVoiceCaptureSinkAdapter(conversations, store, new PlatformEventBus(), Substitute.For<IAuditService>());

        await sink.SubmitAsync(SinkFixture(), CancellationToken.None);

        await store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default);
    }
}
