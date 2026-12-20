extern alias MailService;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MimeKit;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.ServiceRoutes;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Core.Email;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.Postgres;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Pro.CsatRunner.Adapters.Email;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.CsatRunner.Diagnostics;
using Verbara.Sdk.Pro.CsatRunner.Options;
using Verbara.Sdk.Pro.CsatRunner.Tokens;
using CsatCaptureForwardOptions = MailService::Verbara.Platform.Mail.Services.CsatCaptureForwardOptions;
using CsatEmailDispatch = MailService::Verbara.Platform.Mail.Services.CsatEmailDispatch;
using CsatReplyMailHandler = MailService::Verbara.Platform.Mail.Services.CsatReplyMailHandler;
using CsatReplyOutcome = MailService::Verbara.Platform.Mail.Services.CsatReplyOutcome;
using HttpCsatEmailCaptureForwarder = MailService::Verbara.Platform.Mail.Services.HttpCsatEmailCaptureForwarder;
using PostgresCsatEmailDispatchResolver = MailService::Verbara.Platform.Mail.Services.PostgresCsatEmailDispatchResolver;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-email-reply-recorded (#724): a CSAT survey sent by email is answered by the customer, and the rating is
/// recorded. The survey goes out through Pro's email channel adapter and the Api's <see cref="CsatEmailDispatcherAdapter"/>;
/// the reply is read by the mail service's real <see cref="CsatReplyMailHandler"/> and
/// <see cref="PostgresCsatEmailDispatchResolver"/>, and forwarded by its real <see cref="HttpCsatEmailCaptureForwarder"/>
/// to <c>POST /api/v1/csat/responses/email</c> of an in-process Api host, all over the same migrated Testcontainers
/// PostgreSQL. Before the fix the Api wrote no <c>csat_pending_dispatches</c> row, so a reply whose token checked out
/// ended as NoCorrelation.
/// </summary>
/// <remarks>
/// The only stand-in is the Api's email service toward the mail service (<see cref="OutboxEmailService"/>): it keeps
/// each email it is asked to send and, per test, runs a probe or fails, so the tests can see what the adapter did
/// before and around the send.
/// </remarks>
public sealed class CsatEmailReplyRecordedLiveDbTests
    : IClassFixture<Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private const string Secret = "csat-724-test-reply-secret";
    private const string ServiceKey = "csat-724-test-service-key";
    private const string ReplyDomain = "csat.lab.test";
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer _postgres;

    public CsatEmailReplyRecordedLiveDbTests(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        => _postgres = postgres;

    // ─── The reply records a rating, through the capture endpoint ────────────────────────────────────────────────

    [Fact]
    public async Task SendAsync_ShouldLetTheReplyRecordOneRating_WhenTheCustomerRepliesToTheSurveyEmail()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedQueueConversationAsync("ten-a", "Billing");

        var sent = await env.SendSurveyAsync("ten-a", conversationId, surveyId, "customer@lab.test");

        var first = await env.ReplyAsync(sent, "5");
        var second = await env.ReplyAsync(sent, "5");

        using var scope = new AssertionScope();
        sent.Recipients.Select(r => r.Email).Should().Equal(["customer@lab.test"]);
        sent.Subject.Should().Be("How did we do?");
        sent.TextBody.Should().Be("Reply with a number from 1 to 5.");
        sent.ReplyToAddress.Should().StartWith("csat+").And.EndWith("@" + ReplyDomain);
        first.Should().Be(CsatReplyOutcome.Captured, "the reply's token resolves to the dispatch the Api recorded");
        second.Should().Be(CsatReplyOutcome.Captured, "the same reply read again still correlates");
        env.Captures.Should().Equal(
            [
                new Capture("ten-a", surveyId, "Billing", conversationId, 5, HttpStatusCode.OK, 1),
                new Capture("ten-a", surveyId, "Billing", conversationId, 5, HttpStatusCode.OK, 0),
            ],
            "the endpoint records the rating against the queue that owned the conversation, once per dispatch (#697)");
        (await env.EmailRatingsAsync()).Should().Equal([$"ten-a|{conversationId}|Billing|5"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplyAsync_ShouldReachTheCaptureEndpointOnlyOnTheInternalPort_WhenTheFixtureMarksOrOmitsIt(bool onInternalPort)
    {
        await using var env = await Env.CreateAsync(_postgres, onInternalPort);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedQueueConversationAsync("ten-a", "Billing");
        var sent = await env.SendSurveyAsync("ten-a", conversationId, surveyId, "customer@lab.test");

        var reply = async () => await env.ReplyAsync(sent, "4");

        if (onInternalPort)
        {
            (await reply.Should().NotThrowAsync()).Which.Should().Be(CsatReplyOutcome.Captured);
            (await env.EmailRatingsAsync()).Should().Equal([$"ten-a|{conversationId}|Billing|4"]);
        }
        else
        {
            // The fixture's internal-port marker must be what lets the capture answer, never a no-op.
            (await reply.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.MisdirectedRequest);
            (await env.EmailRatingsAsync()).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task SendAsync_ShouldRecordOneDispatch_WhenTheSameSurveyEmailIsSentTwice()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedQueueConversationAsync("ten-a", "Billing");
        var request = env.Request("ten-a", conversationId);

        await env.Adapter.SendAsync(request, CancellationToken.None);
        var again = async () => await env.Adapter.SendAsync(request, CancellationToken.None);

        await again.Should().NotThrowAsync("a repeated send of the same survey email is not an error");
        using var scope = new AssertionScope();
        env.Outbox.Should().HaveCount(2);
        (await env.DispatchCountAsync()).Should().Be(1, "both sends carry the same reply address, so one row resolves it");
        (await env.ReplyAsync(env.Outbox[^1], "4")).Should().Be(CsatReplyOutcome.Captured);
        env.Captures.Should().Equal(new Capture("ten-a", surveyId, "Billing", conversationId, 4, HttpStatusCode.OK, 1));
        (await env.EmailRatingsAsync()).Should().Equal([$"ten-a|{conversationId}|Billing|4"]);
    }

    [Fact]
    public async Task SendAsync_ShouldKeepEachSurveyInItsTenant_WhenTwoTenantsSurveyTheSameAddress()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyA = await env.SeedCsatSurveyAsync("ten-a");
        var surveyB = await env.SeedCsatSurveyAsync("ten-b");
        var conversationA = await env.SeedQueueConversationAsync("ten-a", "Billing");
        var conversationB = await env.SeedQueueConversationAsync("ten-b", "Support");

        var sentA = await env.SendSurveyAsync("ten-a", conversationA, surveyA, "shared@lab.test");
        var sentB = await env.SendSurveyAsync("ten-b", conversationB, surveyB, "shared@lab.test");

        (await env.ReplyAsync(sentB, "2")).Should().Be(CsatReplyOutcome.Captured);
        (await env.ReplyAsync(sentA, "4")).Should().Be(CsatReplyOutcome.Captured);

        using var scope = new AssertionScope();
        env.Captures.Should().Equal(
            new Capture("ten-b", surveyB, "Support", conversationB, 2, HttpStatusCode.OK, 1),
            new Capture("ten-a", surveyA, "Billing", conversationA, 4, HttpStatusCode.OK, 1));
        (await env.EmailRatingsAsync()).Should().Equal(
            [$"ten-a|{conversationA}|Billing|4", $"ten-b|{conversationB}|Support|2"],
            "each rating is stored in its own tenant and conversation, and no other");
        (await env.DispatchTenantsAsync()).Should().BeEquivalentTo(["ten-a", "ten-b"]);
    }

    [Fact]
    public async Task SendAsync_ShouldRecordEachSurvey_WhenTheSameConversationIsSurveyedAgain()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedQueueConversationAsync("ten-a", "Billing");

        var firstSurvey = await env.SendSurveyAsync("ten-a", conversationId, surveyId, "customer@lab.test");
        var secondSurvey = await env.SendSurveyAsync("ten-a", conversationId, surveyId, "customer@lab.test");

        (await env.ReplyAsync(secondSurvey, "3")).Should().Be(CsatReplyOutcome.Captured);
        (await env.ReplyAsync(firstSurvey, "1")).Should().Be(CsatReplyOutcome.Captured);

        using var scope = new AssertionScope();
        (await env.DispatchCountAsync()).Should().Be(2, "each survey email has the row its own reply address resolves to");
        env.Captures.Select(c => (c.Status, c.TotalResponses)).Should().Equal(
            [(HttpStatusCode.OK, 1), (HttpStatusCode.OK, 0)], "the conversation's survey keeps the first rating (#697)");
        (await env.EmailRatingsAsync()).Should().Equal([$"ten-a|{conversationId}|Billing|3"]);
    }

    // ─── The dispatch row is written, and committed, before the email is sent ───────────────────────────────────

    [Fact]
    public async Task SendAsync_ShouldHaveTheDispatchResolvable_WhenTheEmailIsHandedToTheEmailService()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedQueueConversationAsync("ten-a", "Billing");
        var request = env.Request("ten-a", conversationId);
        CsatEmailDispatch? atSend = null;
        env.OnSend = async message => atSend = await env.ResolveOnAnotherConnectionAsync(message.ReplyToAddress!);

        await env.Adapter.SendAsync(request, CancellationToken.None);

        env.Outbox.Should().ContainSingle();
        atSend.Should().Be(
            new CsatEmailDispatch("ten-a", surveyId, "Billing", conversationId),
            "the row is committed before the email leaves, so a reply that arrives at once finds it");
    }

    [Fact]
    public async Task SendAsync_ShouldSendNothing_WhenTheDispatchRowCannotBeWritten()
    {
        await using var env = await Env.CreateAsync(_postgres);
        await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedQueueConversationAsync("ten-a", "Billing");
        await env.RefuseDispatchInsertsAsync();

        var act = async () => await env.Adapter.SendAsync(env.Request("ten-a", conversationId), CancellationToken.None);

        await act.Should().ThrowAsync<PostgresException>().WithMessage("*dispatch insert refused by the test*");
        env.Outbox.Should().BeEmpty("a survey whose reply could not be resolved is not sent");
        (await env.DispatchCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SendAsync_ShouldLeaveTheDispatchResolvable_WhenTheEmailServiceFails()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedQueueConversationAsync("ten-a", "Billing");
        env.OnSend = _ => throw new HttpRequestException("mail service answered 502 after delivering the email");

        var act = async () => await env.Adapter.SendAsync(env.Request("ten-a", conversationId), CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
        env.OnSend = null;
        using var scope = new AssertionScope();
        (await env.DispatchCountAsync()).Should().Be(1, "the row was written before the send was attempted");
        (await env.ReplyAsync(env.Outbox.Should().ContainSingle().Subject, "5"))
            .Should().Be(CsatReplyOutcome.Captured, "an email reported failed may still have been delivered and answered");
        (await env.EmailRatingsAsync()).Should().Equal([$"ten-a|{conversationId}|Billing|5"]);
        surveyId.Should().NotBeEmpty();
    }

    // ─── A survey that cannot be recorded is not sent ────────────────────────────────────────────────────────────

    [Fact]
    public async Task SendAsync_ShouldThrowWithoutSendingOrRecording_WhenTheReplyAddressBelongsToAnotherTenant()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedQueueConversationAsync("ten-b", "Billing");

        var act = async () => await env.Adapter.SendAsync(
            env.Request("ten-a", conversationId, tokenTenant: "ten-b"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another tenant*");
        env.Outbox.Should().BeEmpty();
        (await env.DispatchCountAsync()).Should().Be(0);
        surveyId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task SendAsync_ShouldThrowWithoutSendingOrRecording_WhenTheTenantHasNoActiveCsatSurvey()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var conversationId = await env.SeedQueueConversationAsync("ten-a", "Billing");

        var act = async () => await env.SendSurveyAsync("ten-a", conversationId, EntityId.New().Value, "customer@lab.test");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no active CSAT survey*");
        env.Outbox.Should().BeEmpty("a reply to it could not be recorded against any survey");
        (await env.DispatchCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SendAsync_ShouldThrowWithoutSendingOrRecording_WhenTheConversationResolvesToNoQueue()
    {
        await using var env = await Env.CreateAsync(_postgres);
        await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = await env.SeedConversationAsync("ten-a", new ConversationOwner(ConversationOwnerKind.Agent, EntityId.New()));

        var act = async () => await env.Adapter.SendAsync(env.Request("ten-a", conversationId), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no queue*");
        env.Outbox.Should().BeEmpty("the capture endpoint refuses a rating without a queue, so a reply could not be recorded");
        (await env.DispatchCountAsync()).Should().Be(0);
    }

    /// <summary>What the mail service's forwarder posted to the capture endpoint, and what the endpoint answered.</summary>
    private sealed record Capture(
        string TenantId, string SurveyId, string QueueName, string ConversationId, int Rating, HttpStatusCode Status, int? TotalResponses);

    /// <summary>
    /// A migrated database, the Postgres stores, the Api adapter behind Pro's email adapter, the mail service's reply
    /// path, and an in-process Api host whose capture endpoint the reply is forwarded to.
    /// </summary>
    private sealed class Env : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly ServiceProvider _services;
        private readonly NpgsqlDataSource _db;
        private readonly EmailCsatChannelAdapter _proAdapter;
        private readonly CsatReplyMailHandler _handler;
        private readonly CsatRunnerMetrics _metrics;
        private readonly CaptureApiHost _api;
        private readonly HttpClient _apiClient;

        private Env(string connectionString, bool onInternalPort)
        {
            _connectionString = connectionString;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMetrics();
            services.AddDataProtection().SetApplicationName("Verbara.Platform.Api.Tests");
            services.AddPostgresStorage(connectionString);
            _services = services.BuildServiceProvider();
            _db = _services.GetRequiredService<NpgsqlDataSource>();

            var clock = Substitute.For<TimeProvider>();
            clock.GetUtcNow().Returns(Now);

            var options = new CsatRunnerOptions();
            options.Email.ReplyToDomain = ReplyDomain;
            options.Email.TokenSigningSecret = Secret;
            Signer = new HmacCsatReplyTokenSigner(options);

            Adapter = new CsatEmailDispatcherAdapter(
                new OutboxEmailService(this),
                Signer,
                _services.GetRequiredService<IConversationStore>(),
                _services.GetRequiredService<IQueueStore>(),
                _services.GetRequiredService<ISurveyStore>(),
                options.Email.TokenTtl,
                _db,
                clock);

            _metrics = new CsatRunnerMetrics(_services.GetRequiredService<IMeterFactory>());
            _proAdapter = new EmailCsatChannelAdapter(
                new FixedTemplateProvider(), Adapter, Signer, options, _metrics, clock);

            _api = new CaptureApiHost(connectionString);
            // The mail service calls the Api's internal port; the marker makes the in-process host see that port.
            _apiClient = onInternalPort
                ? _api.CreateDefaultClient(InternalPortRequests.MarkerHandler(), new RecordingHandler(Captures))
                : _api.CreateDefaultClient(new RecordingHandler(Captures));
            var forwarder = new HttpCsatEmailCaptureForwarder(
                new SingleClientFactory(_apiClient),
                Options.Create(new CsatCaptureForwardOptions { ApiBaseAddress = "http://localhost", ServiceKey = ServiceKey }));
            _handler = new CsatReplyMailHandler(Signer, new PostgresCsatEmailDispatchResolver(_db), forwarder, timeProvider: clock);
        }

        public HmacCsatReplyTokenSigner Signer { get; }
        public CsatEmailDispatcherAdapter Adapter { get; }

        /// <summary>Every email the adapter handed to the email service, in order (also one whose send then failed).</summary>
        public List<EmailMessage> Outbox { get; } = [];

        /// <summary>Runs inside the email service's send, after the email joined <see cref="Outbox"/>; may throw.</summary>
        public Func<EmailMessage, Task>? OnSend { get; set; }

        public List<Capture> Captures { get; } = [];

        public static async Task<Env> CreateAsync(
            Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres, bool onInternalPort = true)
        {
            var name = $"csat_{Guid.NewGuid():N}";
            await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
            await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
                await cmd.ExecuteNonQueryAsync();
            var connectionString = postgres.ConnectionStringFor(name);
            DatabaseMigrationService.ApplyMigrations(connectionString);
            var env = new Env(connectionString, onInternalPort);
            _ = env._api.Server;
            return env;
        }

        public async Task<string> SeedCsatSurveyAsync(string tenant)
        {
            var survey = new Survey
            {
                SurveyId = EntityId.New(),
                TenantId = new TenantId(tenant),
                Name = "CSAT",
                Type = SurveyType.Csat,
                Questions =
                [
                    new SurveyQuestion
                    {
                        QuestionId = EntityId.From(SurveyQuestionIds.CsatRating), Text = "How did we do?", Type = SurveyQuestionType.Scale,
                    },
                ],
            };
            await _services.GetRequiredService<ISurveyStore>().SaveAsync(survey, CancellationToken.None);
            return survey.SurveyId.Value;
        }

        /// <summary>Seeds a closed email conversation owned by a new queue of that name and returns the conversation's id.</summary>
        public async Task<string> SeedQueueConversationAsync(string tenant, string queueName)
        {
            var queue = new Queue { QueueId = EntityId.New(), TenantId = new TenantId(tenant), Name = queueName, CreatedAt = Now };
            await _services.GetRequiredService<IQueueStore>().SaveAsync(queue, CancellationToken.None);
            return await SeedConversationAsync(tenant, new ConversationOwner(ConversationOwnerKind.Queue, queue.QueueId));
        }

        /// <summary>Seeds a closed email conversation with that owner and returns its id.</summary>
        public async Task<string> SeedConversationAsync(string tenant, ConversationOwner owner)
        {
            var conversation = new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = new TenantId(tenant),
                ContactId = EntityId.New(),
                Channel = ChannelType.Email,
                Owner = owner,
                State = ConversationState.Closed,
                CreatedAt = Now,
            };
            await _services.GetRequiredService<IConversationStore>().SaveAsync(conversation, CancellationToken.None);
            return conversation.ConversationId.Value;
        }

        /// <summary>The request Pro's email adapter makes, with a reply token signed for <paramref name="tokenTenant"/>.</summary>
        public CsatEmailRequest Request(string tenant, string conversationId, string? tokenTenant = null)
        {
            var token = Signer.Sign(tokenTenant ?? tenant, conversationId, EntityId.New().Value, Now);
            return new CsatEmailRequest
            {
                TenantId = tenant,
                RecipientAddress = "customer@lab.test",
                Subject = "How did we do?",
                Body = "Reply with a number from 1 to 5.",
                ReplyToAddress = $"csat+{token}@{ReplyDomain}",
            };
        }

        /// <summary>Sends one survey through Pro's email adapter (the orchestrator's call) and returns the email that went out.</summary>
        public async Task<EmailMessage> SendSurveyAsync(string tenant, string conversationId, string surveyId, string recipient)
        {
            await _proAdapter.DispatchAsync(new CsatDispatchContext
            {
                TenantId = tenant,
                ConversationId = conversationId,
                QueueName = string.Empty,
                SurveyId = surveyId,
                QuestionId = SurveyQuestionIds.CsatRating,
                SurveyResponseId = EntityId.New().Value,
                Locale = "en-US",
                RecipientAddress = recipient,
            });
            return Outbox[^1];
        }

        /// <summary>The customer answers the survey email: a reply to its Reply-To address, read by the mail service.</summary>
        public async Task<CsatReplyOutcome> ReplyAsync(EmailMessage survey, string rating)
        {
            using var reply = new MimeMessage();
            reply.From.Add(MailboxAddress.Parse(survey.Recipients[0].Email));
            reply.To.Add(MailboxAddress.Parse(survey.ReplyToAddress!));
            reply.Subject = "Re: " + survey.Subject;
            reply.Body = new TextPart("plain") { Text = rating + "\n\n> " + survey.TextBody };
            return await _handler.HandleReplyAsync(reply, CancellationToken.None);
        }

        /// <summary>What the mail service resolves this reply address to, read on a connection of its own.</summary>
        public async Task<CsatEmailDispatch?> ResolveOnAnotherConnectionAsync(string replyToAddress)
        {
            var token = replyToAddress["csat+".Length..replyToAddress.IndexOf('@', StringComparison.Ordinal)];
            await using var probe = NpgsqlDataSource.Create(_connectionString);
            return await new PostgresCsatEmailDispatchResolver(probe).ResolveByTokenAsync(token, CancellationToken.None);
        }

        /// <summary>Makes every INSERT into <c>csat_pending_dispatches</c> of this database fail.</summary>
        public async Task RefuseDispatchInsertsAsync()
        {
            await using var cmd = _db.CreateCommand("""
                CREATE FUNCTION refuse_dispatch_insert() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN RAISE EXCEPTION 'dispatch insert refused by the test'; END $$;
                CREATE TRIGGER refuse_dispatch_insert BEFORE INSERT ON csat_pending_dispatches
                FOR EACH ROW EXECUTE FUNCTION refuse_dispatch_insert();
                """);
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Every email rating stored in the database, as <c>tenant|conversation|queue|rating</c>, in order.</summary>
        public async Task<string[]> EmailRatingsAsync()
        {
            var ratings = new List<string>();
            await using var cmd = _db.CreateCommand(
                "SELECT tenant_id, conversation_id, queue_name, rating FROM survey_responses WHERE channel = 'email' " +
                "ORDER BY tenant_id, conversation_id");
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                ratings.Add($"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}|{reader.GetInt32(3)}");
            return [.. ratings];
        }

        public async Task<long> DispatchCountAsync()
        {
            await using var cmd = _db.CreateCommand("SELECT count(*) FROM csat_pending_dispatches WHERE channel = 'email'");
            return (long)(await cmd.ExecuteScalarAsync())!;
        }

        public async Task<string[]> DispatchTenantsAsync()
        {
            var tenants = new List<string>();
            await using var cmd = _db.CreateCommand("SELECT tenant_id FROM csat_pending_dispatches WHERE channel = 'email'");
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                tenants.Add(reader.GetString(0));
            return [.. tenants];
        }

        public async ValueTask DisposeAsync()
        {
            _apiClient.Dispose();
            await _api.DisposeAsync();
            _metrics.Dispose();
            await _services.DisposeAsync();
        }
    }

    /// <summary>The Api's email service toward the mail service: keeps each email it is asked to send, then runs the probe.</summary>
    private sealed class OutboxEmailService(Env env) : IEmailService
    {
        public async ValueTask SendAsync(EmailMessage message, CancellationToken ct)
        {
            env.Outbox.Add(message);
            if (env.OnSend is { } onSend)
                await onSend(message);
        }
    }

    /// <summary>The tenant's email survey template.</summary>
    private sealed class FixedTemplateProvider : ICsatTemplateProvider
    {
        public ValueTask<CsatTemplate?> GetTemplateAsync(string tenantId, string channel, string locale, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CsatTemplate?>(new CsatTemplate
            {
                Subject = "How did we do?", Body = "Reply with a number from 1 to 5.", Locale = "en-US",
            });
    }

    /// <summary>The mail service's named client, pointed at the in-process Api host.</summary>
    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    /// <summary>Records each capture request the forwarder posts and the endpoint's answer; changes neither.</summary>
    private sealed class RecordingHandler(List<Capture> captures) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var original = request.Content;
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            original.Dispose();

            var response = await base.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            int? total = null;
            if (response.IsSuccessStatusCode)
            {
                using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                total = answer.RootElement.GetProperty("totalResponses").GetInt32();
            }

            using var posted = JsonDocument.Parse(body);
            var p = posted.RootElement;
            captures.Add(new Capture(
                request.Headers.GetValues("X-Tenant-Id").Single(),
                p.GetProperty("surveyId").GetString()!,
                p.GetProperty("queueName").GetString()!,
                p.GetProperty("conversationId").GetString()!,
                p.GetProperty("rating").GetInt32(),
                response.StatusCode,
                total));
            return response;
        }
    }

    /// <summary>
    /// The Api host on the test's database, as the composition root builds it, with the CSAT capture endpoint enabled by
    /// a service key: the Asterisk seams stubbed and every Pro feature licensed, as the other live-database hosts do.
    /// </summary>
    private sealed class CaptureApiHost(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("Services:ServiceKey", ServiceKey);
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            TestHostKeyDirectory.UseOwnKeyDirectory(builder);
            builder.ConfigureServices(services =>
            {
                AuthenticatedPlatformApiFactory.SetupTestAuth(
                    services, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("csat-724-unused-key"))), "ten-a", "csat-724-admin");
                AuthenticatedPlatformApiFactory.StubVerbaraHostedServices(services);
                AuthenticatedPlatformApiFactory.RegisterInMemoryStores(services);
                services.AddAllProFeaturesLicensed();
                if (!services.Any(d => d.ServiceType == typeof(byte[])))
                    services.AddSingleton<byte[]>([]);
                services.AddLocalPortMarker();
            });
            return base.CreateHost(builder);
        }
    }
}
