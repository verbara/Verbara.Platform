using System.Diagnostics.Metrics;
using System.Reactive.Subjects;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Core.Email;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.Postgres;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.CsatRunner.DependencyInjection;
using Verbara.Sdk.Pro.CsatRunner.Engine;
using Verbara.Sdk.Pro.CsatRunner.Options;
using Verbara.Sdk.Pro.CsatRunner.Tokens;
using Verbara.Sdk.Pro.Licensing;

// CA2012: NSubstitute records ValueTask-returning calls for `.Returns(...)` matching (mock setup, not a real bug).
#pragma warning disable CA2012

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 1.6 (spec csat "Survey recipient follows the effective channel"; design D-recipient):
/// Platform's <see cref="CsatConversationEndSource"/> feeds Pro's real <see cref="CsatRunnerOrchestrator"/> and channel
/// adapters, built through <c>AddProCsatRunner</c>, with Platform's <see cref="CsatEmailDispatcherAdapter"/> over a
/// migrated Testcontainers PostgreSQL and a recording email service. Before the fix the signal of a webchat
/// conversation preferred to email carried a null recipient, Pro's email adapter threw and <c>csat.error</c> counted 1.
/// </summary>
/// <remarks>
/// Phase A proves the channel choice only (audit F1, split between tasks 1.6 and 2.6): the webchat seam
/// <see cref="ICsatConversationSignal"/> is a recording test double here, so the fallback arm asserts that Pro's
/// webchat adapter was invoked, not that a solicitation was recorded. Task 2.6 proves the recorded solicitation with
/// Platform's real <c>CsatConversationSignalAdapter</c>.
/// </remarks>
public sealed class CsatSurveyRecipientLiveDbTests
    : IClassFixture<Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer>
{
    private const string Tenant = "ten-42";
    private const string SessionAddress = "webchat-0f1e2d3c4b5a69788796a5b4c3d2e1f0";
    private const string WebChatTokenSecret = "csat-webchat-secret-0123456789abcdef";
    private const string EmailReplySecret = "csat-recipient-test-reply-secret-44-bytes-ab";
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer _postgres;

    public CsatSurveyRecipientLiveDbTests(Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres)
        => _postgres = postgres;

    [Fact]
    public async Task AgentClose_ShouldEmailTheContactWithNoCsatError_WhenAWebchatQueuePrefersEmailAndTheContactHasOne()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var queueId = await env.SeedQueueAsync("web-support", preferredChannel: "email");
        var conversationId = await env.SeedClosedConversationAsync(ChannelType.WebChat, queueId, email: "customer@example.com");

        await env.EndAsync(conversationId);
        await env.SettledAsync();

        using var scope = new AssertionScope();
        env.Outbox.Select(m => m.Recipients[0].Email).Should().Equal(["customer@example.com"]);
        env.Errors.Should().Be(0, "the email adapter gets the contact's address");
        env.WebchatSolicitations.Should().BeEmpty("the preferred channel qualifies, so the webchat adapter is not used");
        (await env.DispatchesAsync()).Should().Equal([$"email|{conversationId}|web-support"]);
    }

    [Fact]
    public async Task AgentClose_ShouldInvokeTheWebchatAdapterAndLogOnce_WhenTheContactHasNoEmailAddress()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var queueId = await env.SeedQueueAsync("web-support", preferredChannel: "email");
        var conversationId = await env.SeedClosedConversationAsync(ChannelType.WebChat, queueId, email: null);

        await env.EndAsync(conversationId);
        await env.SettledAsync();

        using var scope = new AssertionScope();
        env.Outbox.Should().BeEmpty("the contact has no email address");
        env.WebchatSolicitations.Should().Equal([$"{Tenant}|{conversationId}|csat_requested"]);
        env.Errors.Should().Be(0);
        var log = env.Logs.Records
            .Where(r => r.Category.EndsWith(nameof(CsatConversationEndSource), StringComparison.Ordinal)
                && r.Level == LogLevel.Information)
            .Should().ContainSingle().Subject;
        log.Message.Should().Contain(conversationId).And.Contain("email").And.Contain("webchat");
    }

    // Task 2.6 (audit round 06, F1): the same fallback through Platform's real CsatConversationSignalAdapter, with the
    // webchat survey token secret set, proves the THEN of "No address on the preferred channel falls back to the
    // conversation's channel" whole: the solicitation is recorded, no email is sent, csat.error is not incremented.
    [Fact]
    public async Task AgentClose_ShouldRecordTheWebchatSolicitationAndSendNoEmail_WhenTheContactHasNoEmailAddressAndTheRealAdapterRuns()
    {
        await using var env = await Env.CreateAsync(_postgres, realWebchatAdapter: true);
        var queueId = await env.SeedQueueAsync("web-support", preferredChannel: "email");
        var conversationId = await env.SeedClosedConversationAsync(ChannelType.WebChat, queueId, email: null);

        await env.EndAsync(conversationId);
        await env.SettledAsync();

        using var scope = new AssertionScope();
        (await env.DispatchesAsync()).Should().Equal(
            [$"webchat|{conversationId}|web-support|{SessionAddress}"], "the webchat solicitation is recorded with the session address");
        env.Outbox.Should().BeEmpty("the contact has no email address");
        env.Errors.Should().Be(0);
        (await env.MessageCountAsync(conversationId)).Should().Be(0, "Platform adds no message to the closed conversation");
        env.Logs.Records
            .Where(r => r.Category.EndsWith(nameof(CsatConversationEndSource), StringComparison.Ordinal)
                && r.Level == LogLevel.Information)
            .Should().ContainSingle().Which.Message.Should().Contain(conversationId).And.Contain("email").And.Contain("webchat");
    }

    [Fact]
    public async Task Close_ShouldEmailTheContact_WhenAnEmailConversationIsOnAQueuePreferredToVoice()
    {
        await using var env = await Env.CreateAsync(_postgres);
        var queueId = await env.SeedQueueAsync("voice-first", preferredChannel: "voice");
        var conversationId = await env.SeedClosedConversationAsync(ChannelType.Email, queueId, email: "customer@example.com");

        await env.EndAsync(conversationId);
        await env.SettledAsync();

        using var scope = new AssertionScope();
        env.Outbox.Select(m => m.Recipients[0].Email).Should().Equal(["customer@example.com"]);
        env.Errors.Should().Be(0);
        env.Skipped.Should().Be(0, "an email conversation is not routed to the voice adapter");
    }

    // csat-email-reply-secret-is-required task 3.1: with no usable Csat:Email:TokenSigningSecret, email does not
    // qualify as the effective channel. Every negative below is read after a positive boundary.

    [Fact]
    public async Task AgentClose_ShouldFallBackToWebchatWithNoCsatError_WhenTheEmailReplySecretIsNotUsable()
    {
        await using var env = await Env.CreateAsync(_postgres, emailReplySecret: null);
        var queueId = await env.SeedQueueAsync("web-support", preferredChannel: "email");
        var conversationId = await env.SeedClosedConversationAsync(ChannelType.WebChat, queueId, email: "customer@example.com");

        await env.EndAsync(conversationId);
        await env.SettledAsync();

        using var scope = new AssertionScope();
        env.WebchatSolicitations.Should().Equal([$"{Tenant}|{conversationId}|csat_requested"], "email does not qualify without the secret");
        env.Outbox.Should().BeEmpty("no survey email is sent without the secret");
        env.Errors.Should().Be(0);
        env.Signals.Should().ContainSingle().Which.PreferredChannel.Should().BeNull();
        env.Logs.Records
            .Where(r => r.Category.EndsWith(nameof(CsatConversationEndSource), StringComparison.Ordinal)
                && r.Level == LogLevel.Information)
            .Should().ContainSingle().Which.Message.Should().Contain(conversationId).And.Contain("email").And.Contain("webchat");
        env.Logs.Records
            .Where(r => r.Level == LogLevel.Warning && r.Message.Contains(CsatEmailReplyTokenSecret.SettingName, StringComparison.Ordinal))
            .Should().ContainSingle("one warning per process names the setting");
    }

    [Fact]
    public async Task Close_ShouldPushNoSignalAndCountNothing_WhenAnEmailConversationHasNoUsableReplySecret()
    {
        await using var env = await Env.CreateAsync(_postgres, emailReplySecret: null);
        var queueId = await env.SeedQueueAsync("email-support", preferredChannel: null);
        var first = await env.SeedClosedConversationAsync(ChannelType.Email, queueId, email: "customer@example.com");
        var second = await env.SeedClosedConversationAsync(ChannelType.Email, queueId, email: "other@example.com");

        // The boundary is the end source itself: once the close handler has returned, a signal would have been pushed.
        await env.EndAsync(first);
        await env.EndAsync(second);

        using var scope = new AssertionScope();
        env.Signals.Should().BeEmpty("an email conversation gets no end signal without a usable reply secret");
        env.Outbox.Should().BeEmpty();
        env.Errors.Should().Be(0);
        env.Dispatched.Should().Be(0);
        (await env.DispatchesAsync()).Should().BeEmpty();
        env.Logs.Records
            .Where(r => r.Level == LogLevel.Warning && r.Message.Contains(CsatEmailReplyTokenSecret.SettingName, StringComparison.Ordinal))
            .Should().ContainSingle("two closes log one warning");
    }

    [Fact]
    public async Task Close_ShouldSurveyBySms_WhenAnEmailConversationPrefersSmsWithoutAUsableReplySecret()
    {
        await using var env = await Env.CreateAsync(_postgres, emailReplySecret: null);
        var queueId = await env.SeedQueueAsync("email-support", preferredChannel: "sms");
        var conversationId = await env.SeedClosedConversationAsync(
            ChannelType.Email, queueId, email: "customer@example.com", sms: "+5215550100");

        await env.EndAsync(conversationId);
        await env.SettledAsync();

        using var scope = new AssertionScope();
        env.SmsRecipients.Should().Equal(["+5215550100"], "a qualifying preferred channel other than email is still used");
        var signal = env.Signals.Should().ContainSingle().Subject;
        signal.PreferredChannel.Should().Be("sms");
        signal.RecipientAddress.Should().Be("+5215550100");
        env.Outbox.Should().BeEmpty();
        env.Errors.Should().Be(0);
    }

    [Fact]
    public async Task Close_ShouldPushWithCsatDisabledAndCountDisabled_WhenTheQueueHasCsatOffAndNoUsableReplySecret()
    {
        await using var env = await Env.CreateAsync(_postgres, emailReplySecret: null);
        var queueId = await env.SeedQueueAsync("email-support", preferredChannel: null, enabled: false);
        var conversationId = await env.SeedClosedConversationAsync(ChannelType.Email, queueId, email: "customer@example.com");

        await env.EndAsync(conversationId);
        await env.SettledAsync();

        using var scope = new AssertionScope();
        env.Signals.Should().ContainSingle().Which.CsatEnabled.Should().BeFalse();
        env.SkippedReasons.Should().Equal(["disabled"]);
        env.Outbox.Should().BeEmpty();
        env.Errors.Should().Be(0);
    }

    /// <summary>The Postgres stores, the end source and Pro's CSAT engine as <c>AddProCsatRunner</c> registers it.</summary>
    private sealed class Env : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly PlatformEventBus _bus = new();
        private readonly CsatConversationEndSource _endSource;
        private readonly CsatRunnerOrchestrator _orchestrator;
        private readonly MeterListener _meters = new();
        private readonly RecordingConversationSignal _webchat = new();
        private readonly IDisposable _tap;
        private readonly List<CsatConversationEndedSignal> _signals = [];
        private readonly List<string> _sms = [];
        private readonly List<string> _skippedReasons = [];
        private long _errors;
        private long _skipped;
        private long _dispatched;

        private Env(string connectionString, bool realWebchatAdapter, string? emailReplySecret)
        {
            var services = new ServiceCollection();
            var settings = new Dictionary<string, string?>();
            if (emailReplySecret is not null)
                settings[CsatEmailReplyTokenSecret.SettingName] = emailReplySecret;
            if (realWebchatAdapter)
                settings[CsatWebChatTokenSecret.SettingName] = WebChatTokenSecret;
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            services.AddLogging(b => b.AddProvider(Logs));
            services.AddMetrics();
            services.AddDataProtection().SetApplicationName("Verbara.Platform.Api.Tests");
            services.AddPostgresStorage(connectionString);
            services.AddSingleton(_bus);
            services.AddSingleton<CsatConversationEndSource>();
            services.AddSingleton<ICsatConversationEndSource>(sp => sp.GetRequiredService<CsatConversationEndSource>());
            if (realWebchatAdapter)
                AddRealWebchatAdapter(services);
            else
                services.AddSingleton<ICsatConversationSignal>(_webchat);
            services.AddSingleton<ICsatTemplateProvider, FixedTemplateProvider>();
            var sms = Substitute.For<ICsatSmsDispatcher>();
            sms.SendAsync(Arg.Any<CsatSmsRequest>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                lock (_sms) _sms.Add(ci.Arg<CsatSmsRequest>().RecipientPhone);
                return ValueTask.CompletedTask;
            });
            services.AddSingleton(sms);
            services.AddSingleton(Substitute.For<ICsatVoiceCaptureSink>());
            services.AddSingleton<ICsatEmailDispatcher>(sp => new CsatEmailDispatcherAdapter(
                new OutboxEmailService(Outbox), sp.GetRequiredService<ICsatReplyTokenSigner>(),
                sp.GetRequiredService<IConversationStore>(), sp.GetRequiredService<IQueueStore>(),
                sp.GetRequiredService<ISurveyStore>(), sp.GetRequiredService<CsatRunnerOptions>().Email.TokenTtl,
                sp.GetRequiredService<NpgsqlDataSource>()));
            // As Program.cs: Platform's deferred signer over Csat:Email:TokenSigningSecret, registered first.
            services.AddSingleton<CsatEmailReplyTokenSecret>();
            services.AddSingleton<ICsatReplyTokenSigner, DeferredCsatEmailReplyTokenSigner>();
            services.AddProCsatRunner(csat => csat
                .WithEmail(email => email.ReplyToDomain = "csat.lab.test")
                .WithWebChat(web => web.SystemMessageType = "csat_requested"));

            // The license decision is not under test (Pro's own tests and LicenseGateTests cover it).
            foreach (var d in services.Where(d => d.ServiceType == typeof(ILicenseGuard)).ToList())
                services.Remove(d);
            var licenseGuard = Substitute.For<ILicenseGuard>();
            licenseGuard.CanExecuteAsync(Arg.Any<LicenseFeature>(), Arg.Any<CancellationToken>())
                .Returns(new LicenseGuardResult(true, null));
            services.AddSingleton(licenseGuard);

            _services = services.BuildServiceProvider();
            _endSource = _services.GetRequiredService<CsatConversationEndSource>();
            _orchestrator = _services.GetRequiredService<CsatRunnerOrchestrator>();
            _tap = _endSource.Ended.Subscribe(s => { lock (_signals) _signals.Add(s); });

            var meterFactory = _services.GetRequiredService<IMeterFactory>();
            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, meterFactory)
                    && instrument.Name is "csat.error" or "csat.skipped" or "csat.dispatched")
                    listener.EnableMeasurementEvents(instrument);
            };
            _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (instrument.Name == "csat.error")
                    Interlocked.Add(ref _errors, value);
                else if (instrument.Name == "csat.dispatched")
                    Interlocked.Add(ref _dispatched, value);
                else
                {
                    Interlocked.Add(ref _skipped, value);
                    foreach (var tag in tags)
                    {
                        if (tag.Key == "reason")
                            lock (_skippedReasons) _skippedReasons.Add(tag.Value?.ToString() ?? string.Empty);
                    }
                }
            });
            _meters.Start();
        }

        public LogRecordCapture Logs { get; } = new();

        public List<EmailMessage> Outbox { get; } = [];

        public IReadOnlyList<string> WebchatSolicitations => _webchat.Calls;

        public long Errors => Interlocked.Read(ref _errors);

        public long Skipped => Interlocked.Read(ref _skipped);

        public long Dispatched => Interlocked.Read(ref _dispatched);

        public IReadOnlyList<string> SkippedReasons
        {
            get { lock (_skippedReasons) return [.. _skippedReasons]; }
        }

        /// <summary>The end signals the end source pushed, in order.</summary>
        public IReadOnlyList<CsatConversationEndedSignal> Signals
        {
            get { lock (_signals) return [.. _signals]; }
        }

        /// <summary>The recipient of each SMS survey Pro's SMS adapter dispatched.</summary>
        public IReadOnlyList<string> SmsRecipients
        {
            get { lock (_sms) return [.. _sms]; }
        }

        private IConversationStore Conversations => _services.GetRequiredService<IConversationStore>();

        public static async Task<Env> CreateAsync(
            Conversations.ConversationClockReconcileLiveDbTests.PostgresContainer postgres, bool realWebchatAdapter = false,
            string? emailReplySecret = EmailReplySecret)
        {
            var name = $"csatrcpt_{Guid.NewGuid():N}";
            await using (var admin = NpgsqlDataSource.Create(postgres.ConnectionStringFor("postgres")))
            await using (var cmd = admin.CreateCommand($"CREATE DATABASE {name}"))
                await cmd.ExecuteNonQueryAsync();
            var connectionString = postgres.ConnectionStringFor(name);
            DatabaseMigrationService.ApplyMigrations(connectionString);
            var env = new Env(connectionString, realWebchatAdapter, emailReplySecret);
            await env._services.GetRequiredService<ISurveyStore>().SaveAsync(new Survey
            {
                SurveyId = EntityId.New(),
                TenantId = new TenantId(Tenant),
                Name = "CSAT",
                Type = SurveyType.Csat,
                Questions =
                [
                    new SurveyQuestion
                    {
                        QuestionId = EntityId.From(SurveyQuestionIds.CsatRating), Text = "How did we do?", Type = SurveyQuestionType.Scale,
                    },
                ],
            }, CancellationToken.None);
            await env._orchestrator.StartAsync(CancellationToken.None);
            await env.WaitForOrchestratorSubscriptionAsync();
            return env;
        }

        // The orchestrator subscribes to the end source after StartAsync returns (its ExecuteAsync runs on the pool).
        private async Task WaitForOrchestratorSubscriptionAsync()
        {
            var subject = (Subject<CsatConversationEndedSignal>)_endSource.Ended;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!subject.HasObservers)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("The orchestrator did not subscribe within 10 s.");
                await Task.Delay(10); // fence-allow: LOOP-DRIVER — bounded poll (10 s) on the orchestrator's pool-thread subscription
            }
        }

        public async Task<EntityId> SeedQueueAsync(string name, string? preferredChannel, bool enabled = true)
        {
            var queue = new Queue
            {
                QueueId = EntityId.New(),
                TenantId = new TenantId(Tenant),
                Name = name,
                Csat = new CsatConfig(enabled, preferredChannel, null, 100),
                CreatedAt = Now,
            };
            await _services.GetRequiredService<IQueueStore>().SaveAsync(queue, CancellationToken.None);
            return queue.QueueId;
        }

        /// <summary>A Closed conversation owned by its queue, for a contact with or without an email address.</summary>
        public async Task<string> SeedClosedConversationAsync(ChannelType channel, EntityId queueId, string? email, string? sms = null)
        {
            var contact = new Contact
            {
                ContactId = EntityId.New(), TenantId = new TenantId(Tenant), PreferredLanguage = "en-US", CreatedAt = Now,
            };
            if (email is not null)
                contact.AddAddress(new ChannelAddress(ChannelType.Email, email));
            if (sms is not null)
                contact.AddAddress(new ChannelAddress(ChannelType.Sms, sms));
            await _services.GetRequiredService<IContactStore>().SaveAsync(contact, CancellationToken.None);

            var conversation = new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = new TenantId(Tenant),
                ContactId = contact.ContactId,
                Channel = channel,
                State = ConversationState.Closed,
                CreatedAt = Now,
            };
            conversation.Owner = ConversationOwner.ForQueue(queueId);
            if (channel == ChannelType.WebChat)
                conversation.SetMetadata(WebChatConversationMetadata.SessionAddressKey, SessionAddress);
            await Conversations.SaveAsync(conversation, CancellationToken.None);
            return conversation.ConversationId.Value;
        }

        /// <summary>The agent's close: the end source resolves the signal and pushes it to the orchestrator.</summary>
        public Task EndAsync(string conversationId) => _endSource.HandleClosedAsync(
            new ConversationStateChangedEvent(
                Tenant, conversationId, nameof(ConversationState.WrapUp), nameof(ConversationState.Closed)),
            CancellationToken.None);

        /// <summary>Waits up to 10 s for the engine's outcome: an email, a webchat call, a csat.error or a skip.</summary>
        public async Task SettledAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                int outcomes;
                lock (Outbox) outcomes = Outbox.Count;
                if (outcomes + WebchatSolicitations.Count + SmsRecipients.Count + Errors + Skipped + await WebchatRowCountAsync() > 0)
                    return;
                await Task.Delay(20); // fence-allow: LOOP-DRIVER — bounded poll (10 s) on the fire-and-forget orchestrator's outcome
            }

            throw new TimeoutException("The CSAT engine produced no outcome within 10 s.");
        }

        /// <summary>
        /// Every <c>csat_pending_dispatches</c> row as <c>channel|conversation|queue</c>, and a webchat row's
        /// <c>|session address</c>.
        /// </summary>
        public async Task<string[]> DispatchesAsync()
        {
            var rows = new List<string>();
            await using var cmd = _services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
                "SELECT channel, conversation_id, coalesce(queue_name, ''), " +
                "CASE WHEN channel = 'webchat' THEN '|' || (to_jsonb(d) ->> 'session_address') ELSE '' END " +
                "FROM csat_pending_dispatches d ORDER BY sent_at, dispatch_id");
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add($"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}{(reader.IsDBNull(3) ? "" : reader.GetString(3))}");
            return [.. rows];
        }

        private async Task<long> WebchatRowCountAsync()
        {
            await using var cmd = _services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
                "SELECT count(*) FROM csat_pending_dispatches WHERE channel = 'webchat'");
            return (long)(await cmd.ExecuteScalarAsync())!;
        }

        /// <summary>The messages stored for <paramref name="conversationId"/>, read from PostgreSQL.</summary>
        public async Task<long> MessageCountAsync(string conversationId)
        {
            await using var cmd = _services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
                "SELECT count(*) FROM messages WHERE tenant_id = @TenantId AND conversation_id = @ConversationId");
            cmd.Parameters.Add(new NpgsqlParameter("TenantId", NpgsqlTypes.NpgsqlDbType.Text) { Value = Tenant });
            cmd.Parameters.Add(new NpgsqlParameter("ConversationId", NpgsqlTypes.NpgsqlDbType.Text) { Value = conversationId });
            return (long)(await cmd.ExecuteScalarAsync())!;
        }

        /// <summary>
        /// Platform's real webchat seam and what it reads: the webchat survey token secret (configured), the
        /// PostgreSQL solicitation store, the webchat session registry and socket transport of this process (no visitor
        /// is connected here), and the real conversation service over the Postgres stores, so a conversation message
        /// would be stored if the seam sent one.
        /// </summary>
        private static void AddRealWebchatAdapter(IServiceCollection services)
        {
            services.AddSingleton<IClock, SystemClock>();
            services.AddSingleton(Substitute.For<Verbara.Platform.Channels.Core.IChannelRegistry>());
            services.AddSingleton(Substitute.For<Verbara.Platform.Conversations.Services.IConversationLifecycleService>());
            Verbara.Platform.Switchboard.ServiceCollectionExtensions.AddSwitchboard(services);
            services.AddSingleton<CsatWebChatTokenSecret>();
            services.AddSingleton<DeferredCsatWebChatTokens>();
            services.AddSingleton<ICsatWebChatTokenSigner>(sp => sp.GetRequiredService<DeferredCsatWebChatTokens>());
            services.AddSingleton<ICsatWebChatSolicitationStore>(sp =>
                new PostgresCsatWebChatSolicitationStore(sp.GetRequiredService<NpgsqlDataSource>()));
            Verbara.Platform.Channels.WebChat.ServiceCollectionExtensions.AddWebChat(services);
            services.AddSingleton<ICsatConversationSignal, CsatConversationSignalAdapter>();
        }

        public async ValueTask DisposeAsync()
        {
            await _orchestrator.StopAsync(CancellationToken.None);
            _tap.Dispose();
            _meters.Dispose();
            _bus.Dispose();
            await _services.DisposeAsync();
        }
    }

    /// <summary>Records each webchat solicitation Pro's webchat adapter asks for (a Phase A test double).</summary>
    private sealed class RecordingConversationSignal : ICsatConversationSignal
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_calls) return [.. _calls];
            }
        }

        public ValueTask SendSystemMessageAsync(
            string tenantId, string conversationId, string systemMessageType, CancellationToken cancellationToken = default)
        {
            lock (_calls) _calls.Add($"{tenantId}|{conversationId}|{systemMessageType}");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OutboxEmailService(List<EmailMessage> outbox) : IEmailService
    {
        public ValueTask SendAsync(EmailMessage message, CancellationToken ct)
        {
            lock (outbox) outbox.Add(message);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixedTemplateProvider : ICsatTemplateProvider
    {
        public ValueTask<CsatTemplate?> GetTemplateAsync(string tenantId, string channel, string locale, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CsatTemplate?>(new CsatTemplate
            {
                Subject = "How did we do?", Body = "Reply with a number from 1 to 5.", Locale = "en-US",
            });
    }
}
