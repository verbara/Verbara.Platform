using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NpgsqlTypes;
using Verbara.Platform.Channels.WebChat;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Pro.CsatRunner.Contracts;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 2.6 (design D-webchat "Pending solicitation keyed by the session"; spec csat "Platform
/// records the webchat solicitation" and "Webchat CSAT context reaches the visitor over its socket"; audit round 2, F2
/// and the missed P2): the real host over a Testcontainers PostgreSQL, a visitor session created through the route, the
/// solicitation recorded by Platform's real <see cref="ICsatConversationSignal"/> (what Pro's webchat adapter calls once
/// the conversation is Closed), and the visitor's socket asking with <c>csat_context_request</c>. A visitor message after
/// the close opens a new conversation and re-points the session; the answer still names the closed conversation, on one
/// host and with the close handled by a second host over the same database.
/// </summary>
public sealed class CsatWebChatSolicitationLiveDbTests
    : IClassFixture<Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private const string TenantValue = AuthenticatedPlatformApiFactory.TestTenantId;
    private const string QueueName = "support-tier1";
    private const string Secret = "csat-webchat-secret-0123456789abcdef";
    private static readonly TimeSpan FrameWait = TimeSpan.FromSeconds(15);

    private readonly Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer _postgres;

    public CsatWebChatSolicitationLiveDbTests(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        => _postgres = postgres;

    // Reconnect: the socket was away during the close; on return it replays its offline queue, then asks.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextRequest_ShouldAnswerTheClosedConversation_WhenAQueuedMessageIsReplayedOnReconnect(bool closeOnAnotherHost)
    {
        await using var env = await Env.CreateAsync(_postgres);
        var session = await env.CreateSessionAsync();
        var closed = session.ConversationId;
        await env.CloseAsync(closed);
        await Env.SolicitAsync(closeOnAnotherHost ? env.HostB : env.HostA, closed);

        using var socket = await env.ConnectAsync(session);
        await SendAsync(socket, new WebChatClientMessage("message", "sigo aqui despues del cierre"));
        await SendAsync(socket, new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null));
        var (answer, before) = await ReceiveUntilAsync(socket, WebChatCsatFrames.ContextType);

        session.ConversationId.Should().NotBe(closed, "the replayed message opened a new conversation and re-pointed the session");
        answer["context"].Should().NotBeNull("the closed conversation's survey is still pending: {0}", answer.ToJsonString());
        answer["context"]!["conversationId"]!.GetValue<string>().Should().Be(closed.Value);
        before.Should().NotContain(f => f["type"]!.GetValue<string>() == WebChatCsatFrames.HintType,
            "no socket was attached when the survey was solicited");
        await env.AssertTokenInNoStoredMessageAsync(answer["context"]!["responseToken"]!.GetValue<string>());
    }

    // Open socket: the visitor stays connected through the close and writes once before asking.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextRequest_ShouldAnswerTheClosedConversation_WhenTheVisitorWritesOnTheOpenSocketAfterTheClose(bool closeOnAnotherHost)
    {
        await using var env = await Env.CreateAsync(_postgres);
        var session = await env.CreateSessionAsync();
        var closed = session.ConversationId;
        using var socket = await env.ConnectAsync(session);
        await env.CloseAsync(closed);
        await Env.SolicitAsync(closeOnAnotherHost ? env.HostB : env.HostA, closed);

        if (!closeOnAnotherHost)
        {
            // Same replica: the token-free hint reaches the open socket (fixture hint).
            var (hint, _) = await ReceiveUntilAsync(socket, WebChatCsatFrames.HintType);
            hint.Select(p => p.Key).Should().Equal(
                CsatWebChatSolicitationTests.Fixture("csat-webchat-frames.v1.json")["hint"]!.AsObject().Select(p => p.Key),
                "the hint has exactly the fixture's members: no token");
            hint["conversationId"]!.GetValue<string>().Should().Be(closed.Value);
        }

        await SendAsync(socket, new WebChatClientMessage("message", "una pregunta mas"));
        await SendAsync(socket, new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null));
        var (answer, before) = await ReceiveUntilAsync(socket, WebChatCsatFrames.ContextType);

        session.ConversationId.Should().NotBe(closed, "the message after the close opened a new conversation");
        answer["context"].Should().NotBeNull("the closed conversation's survey is still pending: {0}", answer.ToJsonString());
        answer["context"]!["conversationId"]!.GetValue<string>().Should().Be(closed.Value);
        if (closeOnAnotherHost)
            before.Should().NotContain(f => f["type"]!.GetValue<string>() == WebChatCsatFrames.HintType,
                "the closing host holds no socket of the visitor, so no hint arrives");
    }

    // Same replica: the context frame carries the six frozen fields and a token for that conversation.
    [Fact]
    public async Task ContextRequest_ShouldAnswerTheSixFrozenFields_WhenTheSessionsConversationWasSolicited()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var session = await env.CreateSessionAsync();
        var closed = session.ConversationId;
        await env.CloseAsync(closed);
        await Env.SolicitAsync(env.HostA, closed);
        using var socket = await env.ConnectAsync(session);

        await SendAsync(socket, new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null));
        var (answer, _) = await ReceiveUntilAsync(socket, WebChatCsatFrames.ContextType);

        var context = answer["context"]!.AsObject();
        context.Select(p => p.Key).Should().Equal(
            CsatWebChatSolicitationTests.Fixture("csat-webchat-context.v1.json")["context"]!.AsObject().Select(p => p.Key));
        context["surveyId"]!.GetValue<string>().Should().Be(env.SurveyId);
        context["questionId"]!.GetValue<string>().Should().Be("csat-rating-v1");
        context["channel"]!.GetValue<string>().Should().Be("webchat");
        context["queueName"]!.GetValue<string>().Should().Be(QueueName);
        context["conversationId"]!.GetValue<string>().Should().Be(closed.Value);
        var token = env.HostA.Services.GetRequiredService<Api.Services.ICsatWebChatTokenVerifier>()
            .Verify(context["responseToken"]!.GetValue<string>(), DateTimeOffset.UtcNow);
        token!.ConversationId.Should().Be(closed.Value, "the token's cid equals conversationId");
        (await env.SolicitationRowsAsync()).Should().Equal([$"{closed.Value}|{session.CustomerAddress.Address}|{QueueName}"]);
    }

    // Two sessions of one tenant: only the solicited one gets a context.
    [Fact]
    public async Task ContextRequest_ShouldAnswerTheNoneExample_WhenAnotherSessionOfTheTenantWasSolicited()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var first = await env.CreateSessionAsync();
        var second = await env.CreateSessionAsync();
        await env.CloseAsync(first.ConversationId);
        await Env.SolicitAsync(env.HostA, first.ConversationId);
        using var socket = await env.ConnectAsync(second);

        await SendAsync(socket, new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null));
        var (answer, _) = await ReceiveUntilAsync(socket, WebChatCsatFrames.ContextType);

        JsonNode.DeepEquals(answer, CsatWebChatSolicitationTests.Fixture("csat-webchat-context.v1.json")["_examples"]!["none"])
            .Should().BeTrue(answer.ToJsonString());
    }

    // A rated solicitation is no longer pending.
    [Fact]
    public async Task ContextRequest_ShouldAnswerNull_WhenTheSolicitationWasRated()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var session = await env.CreateSessionAsync();
        var closed = session.ConversationId;
        await env.CloseAsync(closed);
        await Env.SolicitAsync(env.HostA, closed);
        await env.StoreWebchatRatingAsync(closed);
        using var socket = await env.ConnectAsync(session);

        await SendAsync(socket, new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null));
        var (answer, _) = await ReceiveUntilAsync(socket, WebChatCsatFrames.ContextType);

        answer["context"].Should().BeNull();
    }

    // An expired solicitation is no longer pending (the row's expires_at is the token's iat plus the 7-day TTL).
    [Fact]
    public async Task ContextRequest_ShouldAnswerNull_WhenTheSolicitationExpired()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var session = await env.CreateSessionAsync();
        var closed = session.ConversationId;
        await env.CloseAsync(closed);
        await Env.SolicitAsync(env.HostA, closed);
        await env.ExpireSolicitationsAsync();
        using var socket = await env.ConnectAsync(session);

        await SendAsync(socket, new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null));
        var (answer, _) = await ReceiveUntilAsync(socket, WebChatCsatFrames.ContextType);

        answer["context"].Should().BeNull();
    }

    // Two closed conversations of one session, both solicited: the one recorded last is answered.
    [Fact]
    public async Task ContextRequest_ShouldAnswerTheSolicitationRecordedLast_WhenTwoConversationsOfTheSessionArePending()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var session = await env.CreateSessionAsync();
        var first = session.ConversationId;
        await env.CloseAsync(first);
        await Env.SolicitAsync(env.HostA, first);
        using var socket = await env.ConnectAsync(session);
        await SendAsync(socket, new WebChatClientMessage("message", "vuelvo a escribir"));
        await SendAsync(socket, new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null));
        var (firstAnswer, _) = await ReceiveUntilAsync(socket, WebChatCsatFrames.ContextType);
        var second = session.ConversationId;
        second.Should().NotBe(first);
        firstAnswer["context"]!["conversationId"]!.GetValue<string>().Should().Be(first.Value);

        await env.CloseAsync(second);
        await Env.SolicitAsync(env.HostA, second);
        await SendAsync(socket, new WebChatClientMessage(WebChatCsatFrames.ContextRequestType, null));
        var (answer, _) = await ReceiveUntilAsync(socket, WebChatCsatFrames.ContextType);

        answer["context"]!["conversationId"]!.GetValue<string>().Should().Be(second.Value);
        (await env.SolicitationRowsAsync()).Should().HaveCount(2, "both stay recorded; the newer one wins the answer");
    }

    private static Task SendAsync(WebSocket socket, WebChatClientMessage message) =>
        socket.SendAsync(
            JsonSerializer.SerializeToUtf8Bytes(message, WebChatJsonContext.Default.WebChatClientMessage),
            WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Reads frames until one of <paramref name="type"/>; returns it and the frames before it.</summary>
    private static async Task<(JsonObject Frame, IReadOnlyList<JsonObject> Before)> ReceiveUntilAsync(WebSocket socket, string type)
    {
        var before = new List<JsonObject>();
        using var cts = new CancellationTokenSource(FrameWait);
        var buffer = new byte[16384];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, cts.Token);
                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var frame = JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray()))!.AsObject();
            if (frame["type"]?.GetValue<string>() == type)
                return (frame, before);
            before.Add(frame);
        }
    }

    /// <summary>The real host over one database, with the webchat survey token secret configured.</summary>
    private sealed class CsatHost(string connectionString) : AuthenticatedPlatformApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Csat:WebChatTokenSecret", Secret);
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);
            SeedWebChatChannel(host.Services, TenantValue);
            return host;
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        private static readonly TenantId Tenant = new(TenantValue);
        private readonly string _connectionString;
        private readonly HttpClient _client;
        private readonly NpgsqlDataSource _db;
        private CsatHost? _hostB;

        private Env(string connectionString)
        {
            _connectionString = connectionString;
            HostA = new CsatHost(connectionString);
            _client = HostA.CreateClient();
            _db = NpgsqlDataSource.Create(connectionString);
        }

        public CsatHost HostA { get; }

        /// <summary>A second host over the same database: a replica that holds no socket of the visitor.</summary>
        public CsatHost HostB
        {
            get
            {
                if (_hostB is null)
                {
                    _hostB = new CsatHost(_connectionString);
                    _ = _hostB.Services; // build it
                }

                return _hostB;
            }
        }

        public string SurveyId { get; } = EntityId.New().Value;

        private EntityId QueueId { get; } = EntityId.New();

        public static async Task<Env> CreateAsync(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        {
            var name = $"csatweb_{Guid.NewGuid():N}";
            await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
            await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
                await cmd.ExecuteNonQueryAsync();

            var env = new Env(postgres.ConnectionStringFor(name));
            await env.HostA.Services.GetRequiredService<IQueueStore>().SaveAsync(new Queue
            {
                QueueId = env.QueueId, TenantId = Tenant, Name = QueueName,
                Csat = new CsatConfig(true, "webchat", null, 100), CreatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None);
            await env.HostA.Services.GetRequiredService<ISurveyStore>().SaveAsync(new Survey
            {
                SurveyId = EntityId.From(env.SurveyId), TenantId = Tenant, Name = "CSAT", Type = SurveyType.Csat,
                Questions = [new SurveyQuestion
                {
                    QuestionId = EntityId.From(SurveyQuestionIds.CsatRating), Text = "How did we do?", Type = SurveyQuestionType.Scale,
                }],
            }, CancellationToken.None);
            return env;
        }

        /// <summary>A session through the real route, on host A.</summary>
        public async Task<WebChatSession> CreateSessionAsync()
        {
            using var response = await _client.PostAsJsonAsync("/api/v1/webchat/sessions", new { tenantId = TenantValue });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return (await HostA.Services.GetRequiredService<WebChatSessionManager>()
                .GetSessionAsync(body.RootElement.GetProperty("sessionId").GetString()!))!;
        }

        /// <summary>The agent's close of a conversation the CSAT queue handled.</summary>
        public async Task CloseAsync(EntityId conversationId)
        {
            var conversations = HostA.Services.GetRequiredService<IConversationStore>();
            var conversation = (await conversations.GetByIdAsync(Tenant, conversationId, CancellationToken.None))!;
            conversation.State = ConversationState.Closed;
            conversation.Owner = ConversationOwner.ForQueue(QueueId);
            conversation.ClosedAt = DateTimeOffset.UtcNow;
            await conversations.SaveAsync(conversation, CancellationToken.None);
        }

        /// <summary>What Pro's webchat adapter calls on <paramref name="host"/> once the conversation is Closed.</summary>
        public static Task SolicitAsync(CsatHost host, EntityId conversationId) =>
            host.Services.GetRequiredService<ICsatConversationSignal>()
                .SendSystemMessageAsync(TenantValue, conversationId.Value, "csat_requested", CancellationToken.None).AsTask();

        /// <summary>Opens the session's socket on host A and checks the first frame is the fixture's <c>connected</c>.</summary>
        public async Task<WebSocket> ConnectAsync(WebChatSession session)
        {
            var socket = await HostA.Server.CreateWebSocketClient()
                .ConnectAsync(new Uri($"ws://localhost/ws/webchat/{session.SessionId}"), CancellationToken.None);
            var buffer = new byte[8192];
            var first = await socket.ReceiveAsync(buffer, CancellationToken.None);
            JsonNode.DeepEquals(
                    JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, first.Count)),
                    CsatWebChatSolicitationTests.Fixture("csat-webchat-frames.v1.json")["connected"])
                .Should().BeTrue("the connected frame is unchanged");
            return socket;
        }

        public async Task StoreWebchatRatingAsync(EntityId conversationId)
        {
            (await HostA.Services.GetRequiredService<ISurveyResponseStore>().SaveAsync(new SurveyResponse
            {
                ResponseId = EntityId.New(), SurveyId = EntityId.From(SurveyId), TenantId = Tenant,
                ConversationId = conversationId, ContactId = EntityId.From("c-rated"), Answers = [],
                SubmittedAt = DateTimeOffset.UtcNow, Channel = "webchat", QueueName = QueueName, Rating = 5,
                CapturedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None)).Should().BeTrue();
        }

        /// <summary>Moves every webchat solicitation past its token's TTL.</summary>
        public async Task ExpireSolicitationsAsync()
        {
            await using var cmd = _db.CreateCommand(
                "UPDATE csat_pending_dispatches SET expires_at = now() - interval '1 minute' WHERE channel = 'webchat'");
            (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        }

        /// <summary>Every webchat solicitation row as <c>conversation|session address|queue</c>.</summary>
        public async Task<string[]> SolicitationRowsAsync()
        {
            var rows = new List<string>();
            await using var cmd = _db.CreateCommand(
                "SELECT conversation_id, session_address, queue_name FROM csat_pending_dispatches WHERE channel = 'webchat' ORDER BY sent_at");
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add($"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}");
            return [.. rows];
        }

        /// <summary>Spec "Token absent from the transcript": no stored message of the tenant contains the token.</summary>
        public async Task AssertTokenInNoStoredMessageAsync(string token)
        {
            await using var cmd = _db.CreateCommand(
                "SELECT count(*) FROM messages WHERE tenant_id = @TenantId AND content::text LIKE @Token");
            cmd.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = TenantValue });
            cmd.Parameters.Add(new NpgsqlParameter("Token", NpgsqlDbType.Text) { Value = $"%{token}%" });
            ((long)(await cmd.ExecuteScalarAsync())!).Should().Be(0);
            await using var any = _db.CreateCommand("SELECT count(*) FROM messages WHERE tenant_id = @TenantId");
            any.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlDbType.Text) { Value = TenantValue });
            ((long)(await any.ExecuteScalarAsync())!).Should().BeGreaterThan(0, "the visitor's message is stored, so the read is not vacuous");
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            if (_hostB is not null)
                await _hostB.DisposeAsync();
            await HostA.DisposeAsync();
            await _db.DisposeAsync();
        }
    }
}
