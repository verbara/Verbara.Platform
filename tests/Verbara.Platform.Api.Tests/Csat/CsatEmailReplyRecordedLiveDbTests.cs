extern alias MailService;
using System.Diagnostics.Metrics;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Services;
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
using CsatEmailDispatch = MailService::Verbara.Platform.Mail.Services.CsatEmailDispatch;
using CsatReplyMailHandler = MailService::Verbara.Platform.Mail.Services.CsatReplyMailHandler;
using CsatReplyOutcome = MailService::Verbara.Platform.Mail.Services.CsatReplyOutcome;
using ICsatEmailCaptureForwarder = MailService::Verbara.Platform.Mail.Services.ICsatEmailCaptureForwarder;
using PostgresCsatEmailDispatchResolver = MailService::Verbara.Platform.Mail.Services.PostgresCsatEmailDispatchResolver;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-email-reply-recorded (#724): a CSAT survey sent by email is answered by the customer, and the rating is
/// recorded. The survey goes out through Pro's email channel adapter and the Api's <see cref="CsatEmailDispatcherAdapter"/>;
/// the reply is read by the mail service's real <see cref="CsatReplyMailHandler"/> and
/// <see cref="PostgresCsatEmailDispatchResolver"/> over the same migrated Testcontainers PostgreSQL, and the forwarded
/// rating is saved through the real <see cref="ISurveyResponseStore"/> the capture endpoint uses. Before the fix the
/// Api wrote no <c>csat_pending_dispatches</c> row, so a reply whose token checked out ended as NoCorrelation.
/// </summary>
public sealed class CsatEmailReplyRecordedLiveDbTests
    : IClassFixture<Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private const string Secret = "csat-724-test-reply-secret";
    private const string ReplyDomain = "csat.lab.test";
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer _postgres;

    public CsatEmailReplyRecordedLiveDbTests(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        => _postgres = postgres;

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
        env.Forwarded.Should().HaveCount(2);
        env.Forwarded[0].Should().Be(
            new CsatEmailDispatch("ten-a", surveyId, "Billing", conversationId),
            "the rating is recorded against the queue that owned the conversation");
        env.Stored.Should().Equal([true, false], "one email survey dispatch yields one rating (#697)");
        (await env.RatingsAsync("ten-a", conversationId)).Should().Equal([5]);
    }

    [Fact]
    public async Task SendAsync_ShouldRecordOneDispatch_WhenTheSameSurveyEmailIsSentTwice()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = EntityId.New().Value;
        var token = env.Signer.Sign("ten-a", conversationId, EntityId.New().Value, Now);
        var request = new CsatEmailRequest
        {
            TenantId = "ten-a",
            RecipientAddress = "customer@lab.test",
            Subject = "How did we do?",
            Body = "Reply with a number from 1 to 5.",
            ReplyToAddress = $"csat+{token}@{ReplyDomain}",
        };

        await env.Adapter.SendAsync(request, CancellationToken.None);
        var again = async () => await env.Adapter.SendAsync(request, CancellationToken.None);

        await again.Should().NotThrowAsync("a repeated send of the same survey email is not an error");
        using var scope = new AssertionScope();
        env.Outbox.Should().HaveCount(2);
        (await env.DispatchCountAsync()).Should().Be(1, "both sends carry the same reply address, so one row resolves it");
        (await env.ReplyAsync(env.Outbox[^1], "4")).Should().Be(CsatReplyOutcome.Captured);
        env.Forwarded.Should().Equal(new CsatEmailDispatch("ten-a", surveyId, string.Empty, conversationId));
        (await env.RatingsAsync("ten-a", conversationId)).Should().Equal([4]);
    }

    [Fact]
    public async Task SendAsync_ShouldKeepEachSurveyInItsTenant_WhenTwoTenantsSurveyTheSameAddress()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyA = await env.SeedCsatSurveyAsync("ten-a");
        var surveyB = await env.SeedCsatSurveyAsync("ten-b");
        var conversationA = EntityId.New().Value;
        var conversationB = EntityId.New().Value;

        var sentA = await env.SendSurveyAsync("ten-a", conversationA, surveyA, "shared@lab.test");
        var sentB = await env.SendSurveyAsync("ten-b", conversationB, surveyB, "shared@lab.test");

        (await env.ReplyAsync(sentB, "2")).Should().Be(CsatReplyOutcome.Captured);
        (await env.ReplyAsync(sentA, "4")).Should().Be(CsatReplyOutcome.Captured);

        using var scope = new AssertionScope();
        env.Forwarded.Should().Equal(
            new CsatEmailDispatch("ten-b", surveyB, string.Empty, conversationB),
            new CsatEmailDispatch("ten-a", surveyA, string.Empty, conversationA));
        (await env.RatingsAsync("ten-a", conversationA)).Should().Equal([4]);
        (await env.RatingsAsync("ten-b", conversationB)).Should().Equal([2]);
        (await env.DispatchTenantsAsync()).Should().BeEquivalentTo(["ten-a", "ten-b"]);
    }

    [Fact]
    public async Task SendAsync_ShouldRecordEachSurvey_WhenTheSameConversationIsSurveyedAgain()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var conversationId = EntityId.New().Value;

        var firstSurvey = await env.SendSurveyAsync("ten-a", conversationId, surveyId, "customer@lab.test");
        var secondSurvey = await env.SendSurveyAsync("ten-a", conversationId, surveyId, "customer@lab.test");

        (await env.ReplyAsync(secondSurvey, "3")).Should().Be(CsatReplyOutcome.Captured);
        (await env.ReplyAsync(firstSurvey, "1")).Should().Be(CsatReplyOutcome.Captured);

        using var scope = new AssertionScope();
        (await env.DispatchCountAsync()).Should().Be(2, "each survey email has the row its own reply address resolves to");
        env.Stored.Should().Equal([true, false], "the conversation's survey keeps the first rating (#697)");
        (await env.RatingsAsync("ten-a", conversationId)).Should().Equal([3]);
    }

    [Fact]
    public async Task SendAsync_ShouldThrowWithoutSendingOrRecording_WhenTheReplyAddressBelongsToAnotherTenant()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var surveyId = await env.SeedCsatSurveyAsync("ten-a");
        var token = env.Signer.Sign("ten-b", EntityId.New().Value, EntityId.New().Value, Now);
        var request = new CsatEmailRequest
        {
            TenantId = "ten-a",
            RecipientAddress = "customer@lab.test",
            Subject = "How did we do?",
            Body = "Reply with a number from 1 to 5.",
            ReplyToAddress = $"csat+{token}@{ReplyDomain}",
        };

        var act = async () => await env.Adapter.SendAsync(request, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        env.Outbox.Should().BeEmpty();
        (await env.DispatchCountAsync()).Should().Be(0);
        surveyId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task SendAsync_ShouldThrowWithoutSendingOrRecording_WhenTheTenantHasNoActiveCsatSurvey()
    {
        await using var env = await Env.CreateAsync(_postgres);

        var act = async () => await env.SendSurveyAsync("ten-a", EntityId.New().Value, EntityId.New().Value, "customer@lab.test");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no active CSAT survey*");
        env.Outbox.Should().BeEmpty("a reply to it could not be recorded against any survey");
        (await env.DispatchCountAsync()).Should().Be(0);
    }

    /// <summary>A migrated database, the Postgres stores, the Api adapter behind Pro's email adapter, and the mail service's reply path.</summary>
    private sealed class Env : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly NpgsqlDataSource _db;
        private readonly EmailCsatChannelAdapter _proAdapter;
        private readonly CsatReplyMailHandler _handler;
        private readonly CsatRunnerMetrics _metrics;

        private Env(string connectionString)
        {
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

            var email = new OutboxEmailService(Outbox);

            Adapter = new CsatEmailDispatcherAdapter(
                email,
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

            var forwarder = new StoringForwarder(_services.GetRequiredService<ISurveyResponseStore>(), Forwarded, Stored);
            _handler = new CsatReplyMailHandler(Signer, new PostgresCsatEmailDispatchResolver(_db), forwarder, timeProvider: clock);
        }

        public HmacCsatReplyTokenSigner Signer { get; }
        public CsatEmailDispatcherAdapter Adapter { get; }
        public List<EmailMessage> Outbox { get; } = [];
        public List<CsatEmailDispatch> Forwarded { get; } = [];
        public List<bool> Stored { get; } = [];

        public static async Task<Env> CreateAsync(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        {
            var name = $"csat_{Guid.NewGuid():N}";
            await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
            await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
                await cmd.ExecuteNonQueryAsync();
            var connectionString = postgres.ConnectionStringFor(name);
            DatabaseMigrationService.ApplyMigrations(connectionString);
            return new Env(connectionString);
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
            var tenantId = new TenantId(tenant);
            var queue = new Queue { QueueId = EntityId.New(), TenantId = tenantId, Name = queueName, CreatedAt = Now };
            await _services.GetRequiredService<IQueueStore>().SaveAsync(queue, CancellationToken.None);
            var conversation = new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = tenantId,
                ContactId = EntityId.New(),
                Channel = ChannelType.Email,
                Owner = new ConversationOwner(ConversationOwnerKind.Queue, queue.QueueId),
                State = ConversationState.Closed,
                CreatedAt = Now,
            };
            await _services.GetRequiredService<IConversationStore>().SaveAsync(conversation, CancellationToken.None);
            return conversation.ConversationId.Value;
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

        public async Task<int[]> RatingsAsync(string tenant, string conversationId)
        {
            var ratings = new List<int>();
            await using var cmd = _db.CreateCommand(
                "SELECT rating FROM survey_responses WHERE tenant_id = @t AND conversation_id = @c AND channel = 'email'");
            cmd.Parameters.AddWithValue("t", tenant);
            cmd.Parameters.AddWithValue("c", conversationId);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                ratings.Add(reader.GetInt32(0));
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
            _metrics.Dispose();
            await _services.DisposeAsync();
        }
    }

    /// <summary>The Api's email service toward the mail service: keeps each email it is asked to send.</summary>
    private sealed class OutboxEmailService(List<EmailMessage> outbox) : IEmailService
    {
        public ValueTask SendAsync(EmailMessage message, CancellationToken ct)
        {
            outbox.Add(message);
            return ValueTask.CompletedTask;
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

    /// <summary>
    /// Stands in for the HTTP call to <c>POST /api/v1/csat/responses/email</c>: saves the forwarded rating the way the
    /// endpoint's capture does, through the real <see cref="ISurveyResponseStore"/>, and records whether it was stored.
    /// </summary>
    private sealed class StoringForwarder(ISurveyResponseStore store, List<CsatEmailDispatch> forwarded, List<bool> stored)
        : ICsatEmailCaptureForwarder
    {
        public async Task ForwardEmailRatingAsync(CsatEmailDispatch dispatch, int rating, DateTimeOffset capturedAt, CancellationToken ct)
        {
            forwarded.Add(dispatch);
            var conversationId = EntityId.From(dispatch.ConversationId);
            stored.Add(await store.SaveAsync(new SurveyResponse
            {
                ResponseId = EntityId.New(),
                SurveyId = EntityId.From(dispatch.SurveyId),
                TenantId = new TenantId(dispatch.TenantId),
                ConversationId = conversationId,
                ContactId = conversationId,
                Answers = [new SurveyAnswer(EntityId.From(SurveyQuestionIds.CsatRating), rating.ToString(System.Globalization.CultureInfo.InvariantCulture))],
                SubmittedAt = capturedAt,
                Channel = "email",
                QueueName = dispatch.QueueName,
                Rating = rating,
                CapturedAt = capturedAt,
            }, ct));
        }
    }
}
