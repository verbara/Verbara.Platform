using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Channels.WebChat;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 2.6 (design D-webchat; spec csat "Platform records the webchat solicitation" and
/// "Webchat CSAT context reaches the visitor over its socket"): Platform's <see cref="CsatConversationSignalAdapter"/>
/// records the solicitation instead of sending a conversation message, and <see cref="CsatWebChatContextReader"/>
/// answers the visitor's request with the newest pending one of the session's own address. In process, over the
/// in-memory solicitation store; the PostgreSQL store, the socket and two replicas are covered by
/// <see cref="CsatWebChatSolicitationLiveDbTests"/>. Frames are compared with verbatim copies of the change's fixtures.
/// </summary>
public sealed class CsatWebChatSolicitationTests
{
    private const string Tenant = "ten-42";
    private const string Conversation = "conv-8f2a1c4e";
    private const string Survey = "srv-csat-v1";
    private const string QueueName = "support-tier1";
    private const string SessionAddress = "webchat-0f1e2d3c4b5a69788796a5b4c3d2e1f0";
    private const string Secret = "csat-webchat-secret-0123456789abcdef";

    // ─── The seam call (fixture csat-conversation-signal.v1.json) ─────────────────

    [Fact]
    public async Task SendSystemMessageAsync_ShouldRecordOneSolicitationBoundToTheConversation_WhenTheAgentClosedAWebchatConversation()
    {
        var env = new Env(Secret);
        var call = Fixture("csat-conversation-signal.v1.json");

        await env.Adapter.SendSystemMessageAsync(
            call["tenantId"]!.GetValue<string>(), call["conversationId"]!.GetValue<string>(),
            call["systemMessageType"]!.GetValue<string>(), CancellationToken.None);

        var recorded = env.Recorded.Should().ContainSingle().Subject;
        recorded.TenantId.Should().Be(Tenant);
        recorded.ConversationId.Should().Be(Conversation);
        recorded.SessionAddress.Should().Be(SessionAddress, "the conversation's recorded _webchatSessionAddress");
        recorded.SurveyId.Should().Be(Survey);
        recorded.QueueName.Should().Be(QueueName);
        var token = env.Tokens.Verify(recorded.ResponseToken, DateTimeOffset.UtcNow);
        token.Should().NotBeNull("the recorded token is signed with the configured secret");
        token!.ConversationId.Should().Be(Conversation, "the token's cid is the conversation");
        token.SurveyId.Should().Be(Survey, "the token's svi is the resolved survey");
        token.QueueName.Should().Be(QueueName);
        token.Channel.Should().Be("webchat");
        token.IssuedAt.ToUnixTimeSeconds().Should().Be(recorded.IssuedAt.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task SendSystemMessageAsync_ShouldRecordNothing_WhenTheSystemMessageTypeIsNotCsatRequested()
    {
        var env = new Env(Secret);

        await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "survey_started", CancellationToken.None);

        env.Recorded.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("csat-webchat-secret-0123456789a")] // 31 bytes
    public async Task SendSystemMessageAsync_ShouldRecordNothing_WhenTheSecretIsUnsetOrShort(string? secret)
    {
        var env = new Env(secret);

        await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);

        env.Recorded.Should().BeEmpty("no token can be minted");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("webchat-external:cust-1")] // an identity key, not a session address
    public async Task SendSystemMessageAsync_ShouldRecordNothing_WhenTheConversationRecordsNoUsableSessionAddress(string? recorded)
    {
        var env = new Env(Secret, sessionAddress: recorded);

        await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);

        env.Recorded.Should().BeEmpty();
    }

    [Fact]
    public async Task SendSystemMessageAsync_ShouldThrowAndRecordNothing_WhenTheTenantHasNoActiveCsatSurvey()
    {
        var env = new Env(Secret, withSurvey: false);

        var act = async () => await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>("Pro counts one csat.error for a survey that cannot be offered");
        env.Recorded.Should().BeEmpty();
    }

    [Fact]
    public async Task SendSystemMessageAsync_ShouldKeepTheFirstSolicitation_WhenTheConversationIsSolicitedTwice()
    {
        var env = new Env(Secret);

        await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);
        var first = (await env.ReadAsync(SessionAddress)).Context!.ResponseToken;
        await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);

        (await env.ReadAsync(SessionAddress)).Context!.ResponseToken.Should().Be(first, "one rating per conversation and survey");
    }

    // ─── The visitor's request ────────────────────────────────────────────────────

    [Fact]
    public async Task ReadAsync_ShouldAnswerTheSixFrozenFields_WhenTheSessionHasAPendingSolicitation()
    {
        var env = new Env(Secret);
        await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);

        var frame = await env.ReadAsync(SessionAddress);

        var actual = JsonNode.Parse(Serialize(frame))!;
        var expected = Fixture("csat-webchat-context.v1.json");
        actual["type"]!.GetValue<string>().Should().Be(expected["type"]!.GetValue<string>());
        var context = actual["context"]!.AsObject();
        context.Select(p => p.Key).Should().Equal(expected["context"]!.AsObject().Select(p => p.Key),
            "the context has exactly the six frozen members, in the fixture's order");
        foreach (var member in new[] { "surveyId", "questionId", "channel", "queueName", "conversationId" })
            context[member]!.GetValue<string>().Should().Be(expected["context"]![member]!.GetValue<string>(), member);
        env.Tokens.Verify(context["responseToken"]!.GetValue<string>(), DateTimeOffset.UtcNow)!.ConversationId
            .Should().Be(context["conversationId"]!.GetValue<string>(), "the token's cid equals conversationId");
    }

    [Fact]
    public async Task ReadAsync_ShouldAnswerTheNoneExample_WhenAnotherSessionOfTheTenantWasSolicited()
    {
        var env = new Env(Secret);
        await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);

        var frame = await env.ReadAsync("webchat-11111111111111111111111111111111");

        JsonNode.DeepEquals(JsonNode.Parse(Serialize(frame)), Fixture("csat-webchat-context.v1.json")["_examples"]!["none"])
            .Should().BeTrue(Serialize(frame));
    }

    [Fact]
    public async Task ReadAsync_ShouldAnswerNull_WhenTheSolicitationIsRatedOrExpired()
    {
        var rated = new Env(Secret);
        await rated.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);
        rated.Responses.GetByConversationAsync(new TenantId(Tenant), EntityId.From(Conversation), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SurveyResponse>>([new SurveyResponse
            {
                ResponseId = EntityId.New(), SurveyId = EntityId.From(Survey), TenantId = new TenantId(Tenant),
                ConversationId = EntityId.From(Conversation), ContactId = EntityId.From("c-1"), Answers = [],
                SubmittedAt = DateTimeOffset.UtcNow, Channel = "webchat",
            }]));

        var expired = new Env(Secret, now: DateTimeOffset.UtcNow - HmacCsatWebChatTokenVerifier.Ttl - TimeSpan.FromMinutes(1));
        await expired.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);

        (await rated.ReadAsync(SessionAddress)).Context.Should().BeNull("a webchat rating is stored for its key");
        (await expired.ReadAsync(SessionAddress, DateTimeOffset.UtcNow)).Context.Should().BeNull("its token is past the 7-day TTL");
    }

    [Fact]
    public async Task ReadAsync_ShouldAnswerTheSolicitationRecordedLast_WhenTheSessionHasTwoPending()
    {
        var env = new Env(Secret, extraConversation: "conv-second");
        await env.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);
        await env.Adapter.SendSystemMessageAsync(Tenant, "conv-second", "csat_requested", CancellationToken.None);

        (await env.ReadAsync(SessionAddress)).Context!.ConversationId.Should().Be("conv-second");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("csat-webchat-secret-0123456789a")]
    public async Task ReadAsync_ShouldAnswerNull_WhenTheSecretIsUnsetOrShort(string? secret)
    {
        var recorder = new Env(Secret);
        await recorder.Adapter.SendSystemMessageAsync(Tenant, Conversation, "csat_requested", CancellationToken.None);
        var reader = new CsatWebChatContextReader(recorder.Store, CsatWebChatTokenSecretTests.SecretOf(secret));

        (await reader.ReadAsync(Env.SessionFor(SessionAddress), CancellationToken.None)).Context
            .Should().BeNull("no token recorded under another secret would be accepted");
    }

    // ─── Frames (fixture csat-webchat-frames.v1.json) ─────────────────────────────

    [Fact]
    public void Serialize_ShouldEqualTheFixturesHintAndConnectedFrames_WhenWrittenThroughWebChatJsonContext()
    {
        var frames = Fixture("csat-webchat-frames.v1.json");

        var hint = JsonSerializer.Serialize(WebChatCsatHintFrame.For(Conversation), WebChatJsonContext.Default.WebChatCsatHintFrame);
        var connected = JsonSerializer.Serialize(new WebChatWsMessage("connected", null), WebChatJsonContext.Default.WebChatWsMessage);

        JsonNode.DeepEquals(JsonNode.Parse(hint), frames["hint"]).Should().BeTrue(hint);
        JsonNode.DeepEquals(JsonNode.Parse(connected), frames["connected"]).Should().BeTrue(connected);
        hint.Should().NotContain("v1.", "the hint carries no token");
    }

    // Task 2.9 (boundary matrix note 1): WebChatJsonContext drops null members, the fixture freezes "context": null.
    [Fact]
    public void Serialize_ShouldEqualTheNoneExample_WhenTheContextIsNull()
    {
        var none = Serialize(WebChatCsatContextFrame.For(null));

        JsonNode.DeepEquals(JsonNode.Parse(none), Fixture("csat-webchat-context.v1.json")["_examples"]!["none"])
            .Should().BeTrue($"the frame is {none}");
    }

    [Fact]
    public void Deserialize_ShouldReadTheFixturesRequestFrame_WhenReadThroughWebChatJsonContext()
    {
        var request = Fixture("csat-webchat-frames.v1.json")["request"]!.ToJsonString();

        var message = JsonSerializer.Deserialize(request, WebChatJsonContext.Default.WebChatClientMessage);

        message!.Type.Should().Be(WebChatCsatFrames.ContextRequestType);
    }

    internal static JsonNode Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Csat", "Fixtures", name)))!;

    internal static string Serialize(WebChatCsatContextFrame frame) =>
        JsonSerializer.Serialize(frame, WebChatJsonContext.Default.WebChatCsatContextFrame);

    /// <summary>The adapter over substituted stores holding one webchat conversation on a CSAT queue.</summary>
    private sealed class Env
    {
        private readonly FixedTimeProvider _time;

        public Env(
            string? secret,
            string? sessionAddress = SessionAddress,
            bool withSurvey = true,
            string? extraConversation = null,
            DateTimeOffset? now = null)
        {
            _time = new FixedTimeProvider(now ?? DateTimeOffset.UtcNow);
            var tenant = new TenantId(Tenant);
            var queueId = EntityId.From("q-support-tier1");
            var conversations = Substitute.For<IConversationStore>();
            foreach (var id in new[] { Conversation, extraConversation }.OfType<string>())
            {
                var conversation = new Conversation
                {
                    ConversationId = EntityId.From(id), TenantId = tenant, ContactId = EntityId.From("c-1"),
                    Channel = ChannelType.WebChat, State = ConversationState.Closed, CreatedAt = DateTimeOffset.UtcNow,
                };
                conversation.Owner = ConversationOwner.ForAgent(EntityId.From("agent-1"));
                conversation.QueueId = queueId;
                if (sessionAddress is not null)
                    conversation.SetMetadata(WebChatConversationMetadata.SessionAddressKey, sessionAddress);
                conversations.GetByIdAsync(tenant, EntityId.From(id), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Conversation?>(conversation));
            }

            var queues = Substitute.For<IQueueStore>();
            queues.GetByIdAsync(tenant, queueId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<Queue?>(new Queue
            {
                QueueId = queueId, TenantId = tenant, Name = QueueName,
                Csat = new CsatConfig(true, "webchat", null, 100), CreatedAt = DateTimeOffset.UtcNow,
            }));
            var surveys = Substitute.For<ISurveyStore>();
            surveys.GetActiveAsync(tenant, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Survey>>(withSurvey
                ? [new Survey { SurveyId = EntityId.From(Survey), TenantId = tenant, Name = "CSAT", Type = SurveyType.Csat, Questions = [] }]
                : []));

            Responses = Substitute.For<ISurveyResponseStore>();
            Responses.GetByConversationAsync(default!, default!, default)
                .ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<SurveyResponse>>([]));
            Store = new RecordingStore(new InMemoryCsatWebChatSolicitationStore(Responses));
            var secretValue = CsatWebChatTokenSecretTests.SecretOf(secret);
            Tokens = new DeferredCsatWebChatTokens(secretValue);
            Reader = new CsatWebChatContextReader(Store, secretValue, _time);
            Adapter = new CsatConversationSignalAdapter(
                conversations, queues, surveys, Tokens, Store,
                new WebChatSessionManager(Options.Create(new WebChatOptions())), new WebSocketWebChatTransport(),
                NullLogger<CsatConversationSignalAdapter>.Instance, _time);
        }

        public CsatConversationSignalAdapter Adapter { get; }

        public DeferredCsatWebChatTokens Tokens { get; }

        public ISurveyResponseStore Responses { get; }

        public RecordingStore Store { get; }

        public CsatWebChatContextReader Reader { get; }

        public IReadOnlyList<CsatWebChatSolicitation> Recorded => Store.Recorded;

        public Task<WebChatCsatContextFrame> ReadAsync(string sessionAddress, DateTimeOffset? at = null)
        {
            if (at is { } instant)
                _time.Now = instant;
            return Reader.ReadAsync(SessionFor(sessionAddress), CancellationToken.None);
        }

        public static WebChatSession SessionFor(string sessionAddress) => new()
        {
            SessionId = "s-1",
            ConversationId = EntityId.From("conv-after-the-close"),
            ContactId = EntityId.From("c-1"),
            TenantId = new TenantId(Tenant),
            CustomerAddress = new ChannelAddress(ChannelType.WebChat, sessionAddress),
        };
    }

    /// <summary>The in-memory store, keeping each solicitation it actually stored.</summary>
    private sealed class RecordingStore(InMemoryCsatWebChatSolicitationStore inner) : ICsatWebChatSolicitationStore
    {
        private readonly List<CsatWebChatSolicitation> _seen = [];

        public IReadOnlyList<CsatWebChatSolicitation> Recorded
        {
            get
            {
                lock (_seen)
                    return [.. _seen.DistinctBy(PostgresCsatWebChatSolicitationStore.DispatchIdOf)];
            }
        }

        public async Task SaveAsync(CsatWebChatSolicitation solicitation, CancellationToken ct)
        {
            await inner.SaveAsync(solicitation, ct);
            lock (_seen)
                _seen.Add(solicitation);
        }

        public Task<CsatWebChatSolicitation?> FindPendingAsync(
            TenantId tenantId, string sessionAddress, DateTimeOffset now, CancellationToken ct) =>
            inner.FindPendingAsync(tenantId, sessionAddress, now, ct);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
