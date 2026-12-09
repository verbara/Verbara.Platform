using System.Text.Json.Nodes;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Api.Tests.Logging;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Storage.InMemory;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Pro.CsatRunner.Contracts;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer tasks 1.4 and 1.6 (spec csat "Survey recipient follows the effective channel"; design
/// D-recipient): the signal <see cref="CsatConversationEndSource"/> builds, compared member by member with
/// <c>Fixtures/csat-conversation-ended-signal.v1.json</c> (a verbatim copy of the change's fixture). Only
/// <c>SurveyResponseId</c> is minted per signal, so it is checked for presence, not value.
/// </summary>
public sealed class CsatConversationEndedSignalTests
{
    private const string Tenant = "ten-42";
    private const string SurveyId = "srv-csat-v1";
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static readonly JsonObject Fixture = JsonNode.Parse(
        File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Csat", "Fixtures", "csat-conversation-ended-signal.v1.json")))!
        .AsObject();

    [Fact]
    public async Task HandleClosedAsync_ShouldEqualTheVoiceFixture_WhenAMarkedCallWithAPersistedCustomerChannelWrapsUp()
    {
        using var env = await Env.CreateAsync();
        await env.SeedQueueAsync("support-tier1", preferredChannel: null);
        await env.SeedVoiceCallAsync(email: null);

        var signal = await env.EndAsync("conv-8f2a1c4e", ConversationState.WrapUp);

        AssertEqualsFixture(signal, "voice");
    }

    [Fact]
    public async Task HandleClosedAsync_ShouldEqualWebchatPreferredEmail_WhenTheContactHasAnEmailAddress()
    {
        using var env = await Env.CreateAsync();
        await env.SeedQueueAsync("web-support", preferredChannel: "email");
        await env.SeedWebchatAsync(email: "customer@example.com");

        var signal = await env.EndAsync("conv-5d10b3a7", ConversationState.Closed);

        AssertEqualsFixture(signal, "webchatPreferredEmail");
        env.FallbackLogs().Should().BeEmpty("the preferred channel qualifies");
    }

    [Fact]
    public async Task HandleClosedAsync_ShouldFallBackToWebchatAndLogOnce_WhenTheContactHasNoEmailAddress()
    {
        using var env = await Env.CreateAsync();
        await env.SeedQueueAsync("web-support", preferredChannel: "email");
        await env.SeedWebchatAsync(email: null);

        var signal = await env.EndAsync("conv-5d10b3a7", ConversationState.Closed);

        using var scope = new AssertionScope();
        AssertEqualsFixture(signal, "webchatPreferredEmailFallback");
        var log = env.FallbackLogs().Should().ContainSingle().Subject;
        log.Level.Should().Be(LogLevel.Information);
        log.Message.Should().Contain("conv-5d10b3a7").And.Contain("email").And.Contain("webchat");
    }

    [Fact]
    public async Task HandleClosedAsync_ShouldEqualVoicePreferredEmail_WhenTheCallersContactHasAnEmailAddress()
    {
        using var env = await Env.CreateAsync();
        await env.SeedQueueAsync("support-tier1", preferredChannel: "email");
        await env.SeedVoiceCallAsync(email: "customer@example.com");

        var signal = await env.EndAsync("conv-8f2a1c4e", ConversationState.WrapUp);

        AssertEqualsFixture(signal, "voicePreferredEmail");
    }

    [Fact]
    public async Task HandleClosedAsync_ShouldEqualTheVoiceFixture_WhenACallPreferredToEmailHasNoEmailAddress()
    {
        using var env = await Env.CreateAsync();
        await env.SeedQueueAsync("support-tier1", preferredChannel: "email");
        await env.SeedVoiceCallAsync(email: null);

        var signal = await env.EndAsync("conv-8f2a1c4e", ConversationState.WrapUp);

        AssertEqualsFixture(signal, "voice");
    }

    [Theory]
    [InlineData("voice")]
    [InlineData("webchat")]
    public async Task HandleClosedAsync_ShouldFallBackToEmail_WhenTheQueuePrefersAChannelTheEmailCannotCarry(string preferred)
    {
        using var env = await Env.CreateAsync();
        await env.SeedQueueAsync("CSAT lab", preferredChannel: preferred);
        await env.SeedEmailAsync("conv-1b77d0e2", "customer@example.com");

        var signal = await env.EndAsync("conv-1b77d0e2", ConversationState.Closed);

        using var scope = new AssertionScope();
        signal.PreferredChannel.Should().BeNull("a fallback carries no override");
        signal.RecipientAddress.Should().Be("customer@example.com");
        signal.CustomerChannel.Should().BeNull("only a call has a caller leg");
        env.FallbackLogs().Should().ContainSingle();
    }

    // csat-email-reply-secret-is-required task 3.1 (spec "Survey recipient follows the effective channel"): without a
    // usable Csat:Email:TokenSigningSecret, email does not qualify.

    [Fact]
    public async Task HandleClosedAsync_ShouldEqualWebchatPreferredEmailFallback_WhenTheEmailReplySecretIsNotUsable()
    {
        using var env = await Env.CreateAsync(emailReplySecret: null);
        await env.SeedQueueAsync("web-support", preferredChannel: "email");
        await env.SeedWebchatAsync(email: "customer@example.com");

        var signal = await env.EndAsync("conv-5d10b3a7", ConversationState.Closed);

        using var scope = new AssertionScope();
        AssertEqualsFixture(signal, "webchatPreferredEmailFallback");
        env.FallbackLogs().Should().ContainSingle().Which.Message.Should().Contain("conv-5d10b3a7").And.Contain("email").And.Contain("webchat");
        env.SecretWarnings().Should().ContainSingle().Which.Message.Should().Contain("is not set");
    }

    [Fact]
    public async Task HandleClosedAsync_ShouldEqualTheVoiceFixture_WhenACallPreferredToEmailHasNoUsableReplySecret()
    {
        using var env = await Env.CreateAsync(emailReplySecret: null);
        await env.SeedQueueAsync("support-tier1", preferredChannel: "email");
        await env.SeedVoiceCallAsync(email: "customer@example.com");

        var signal = await env.EndAsync("conv-8f2a1c4e", ConversationState.WrapUp);

        AssertEqualsFixture(signal, "voice");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("csat-email-reply-secret-0123456")] // 31 bytes
    public async Task HandleClosedAsync_ShouldPushNoSignal_WhenAnEmailConversationHasNoUsableReplySecret(string? secret)
    {
        using var env = await Env.CreateAsync(emailReplySecret: secret);
        await env.SeedQueueAsync("CSAT lab", preferredChannel: null);
        await env.SeedEmailAsync("conv-1b77d0e2", "customer@example.com");
        await env.SeedEmailAsync("conv-2c88e1f3", "other@example.com");

        await env.CloseAsync("conv-1b77d0e2");
        await env.CloseAsync("conv-2c88e1f3");

        using var scope = new AssertionScope();
        env.Signals.Should().BeEmpty("the close handlers returned and pushed nothing");
        env.SecretWarnings().Should().ContainSingle("two closes log one warning");
    }

    private static void AssertEqualsFixture(CsatConversationEndedSignal signal, string example)
    {
        var expected = Fixture[example]!.AsObject().DeepClone().AsObject();
        expected.Remove(nameof(CsatConversationEndedSignal.SurveyResponseId));
        var actual = ToNode(signal);
        actual.Remove(nameof(CsatConversationEndedSignal.SurveyResponseId));

        using var scope = new AssertionScope();
        JsonNode.DeepEquals(actual, expected).Should().BeTrue(
            "the signal is the fixture's '{0}' example; expected {1}, got {2}", example, expected.ToJsonString(), actual.ToJsonString());
        signal.SurveyResponseId.Should().NotBeNullOrEmpty();
    }

    private static JsonObject ToNode(CsatConversationEndedSignal s) => new()
    {
        [nameof(s.TenantId)] = s.TenantId,
        [nameof(s.ConversationId)] = s.ConversationId,
        [nameof(s.QueueName)] = s.QueueName,
        [nameof(s.NativeChannel)] = s.NativeChannel,
        [nameof(s.Locale)] = s.Locale,
        [nameof(s.SurveyId)] = s.SurveyId,
        [nameof(s.QuestionId)] = s.QuestionId,
        [nameof(s.SurveyResponseId)] = s.SurveyResponseId,
        [nameof(s.CsatEnabled)] = s.CsatEnabled,
        [nameof(s.PreferredChannel)] = s.PreferredChannel,
        [nameof(s.SamplingRatePercent)] = s.SamplingRatePercent,
        [nameof(s.RecipientAddress)] = s.RecipientAddress,
        [nameof(s.CustomerChannel)] = s.CustomerChannel,
    };

    /// <summary>In-memory stores, a CSAT survey <c>srv-csat-v1</c> and the end source with a capturing logger.</summary>
    private sealed class Env : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly PlatformEventBus _bus = new();
        private readonly CsatConversationEndSource _endSource;
        private readonly List<CsatConversationEndedSignal> _signals = [];
        private readonly IDisposable _tap;
        private readonly LogRecordCapture _logs = new();
        private readonly ILoggerFactory _loggerFactory;
        private EntityId _queueId;

        private Env(string? emailReplySecret)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddInMemoryStorage();
            _services = services.BuildServiceProvider();
            _loggerFactory = LoggerFactory.Create(b => b.AddProvider(_logs));
            _endSource = new CsatConversationEndSource(
                _bus, Conversations, Queues, _services.GetRequiredService<ISurveyStore>(), Contacts,
                CsatEmailReplySecrets.With(emailReplySecret, _loggerFactory.CreateLogger<CsatEmailReplyTokenSecret>()),
                _loggerFactory.CreateLogger<CsatConversationEndSource>());
            _tap = _endSource.Ended.Subscribe(s => _signals.Add(s));
        }

        private IConversationStore Conversations => _services.GetRequiredService<IConversationStore>();

        private IQueueStore Queues => _services.GetRequiredService<IQueueStore>();

        private IContactStore Contacts => _services.GetRequiredService<IContactStore>();

        public static async Task<Env> CreateAsync(string? emailReplySecret = CsatEmailReplySecrets.UsableValue)
        {
            var env = new Env(emailReplySecret);
            await env._services.GetRequiredService<ISurveyStore>().SaveAsync(new Survey
            {
                SurveyId = EntityId.From(SurveyId),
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
            return env;
        }

        public async Task SeedQueueAsync(string name, string? preferredChannel)
        {
            _queueId = EntityId.New();
            await Queues.SaveAsync(new Queue
            {
                QueueId = _queueId,
                TenantId = new TenantId(Tenant),
                Name = name,
                Csat = new CsatConfig(true, preferredChannel, null, 100),
                CreatedAt = Now,
            }, CancellationToken.None);
        }

        /// <summary>
        /// The fixture's call: an agent-owned voice conversation stamped with its first connection's queue, whose
        /// caller leg the bridge persisted as <c>customerChannel</c>; contact <c>+5215550100</c>, locale <c>es-419</c>.
        /// </summary>
        public async Task SeedVoiceCallAsync(string? email)
        {
            var contact = await SeedContactAsync("es-419", new ChannelAddress(ChannelType.Voice, "+5215550100"), email);
            var conversation = NewConversation("conv-8f2a1c4e", contact, ChannelType.Voice);
            conversation.Owner = ConversationOwner.ForAgent(EntityId.From("agent-42"));
            conversation.SetMetadata(CsatQueueResolver.VoiceStampKey, _queueId.Value);
            conversation.SetMetadata("customerChannel", "PJSIP/t-7f3a-0000002a");
            await Conversations.SaveAsync(conversation, CancellationToken.None);
        }

        /// <summary>The fixture's webchat conversation, owned by its queue, for a contact with or without an email.</summary>
        public async Task SeedWebchatAsync(string? email)
        {
            var contact = await SeedContactAsync("en-US", null, email);
            var conversation = NewConversation("conv-5d10b3a7", contact, ChannelType.WebChat);
            conversation.Owner = ConversationOwner.ForQueue(_queueId);
            await Conversations.SaveAsync(conversation, CancellationToken.None);
        }

        public async Task SeedEmailAsync(string conversationId, string email)
        {
            var contact = await SeedContactAsync("en-US", null, email);
            var conversation = NewConversation(conversationId, contact, ChannelType.Email);
            conversation.Owner = ConversationOwner.ForQueue(_queueId);
            await Conversations.SaveAsync(conversation, CancellationToken.None);
        }

        private async Task<EntityId> SeedContactAsync(string locale, ChannelAddress? address, string? email)
        {
            var contact = new Contact
            {
                ContactId = EntityId.New(), TenantId = new TenantId(Tenant), PreferredLanguage = locale, CreatedAt = Now,
            };
            if (address is not null)
                contact.AddAddress(address);
            if (email is not null)
                contact.AddAddress(new ChannelAddress(ChannelType.Email, email));
            await Contacts.SaveAsync(contact, CancellationToken.None);
            return contact.ContactId;
        }

        private static Conversation NewConversation(string id, EntityId contactId, ChannelType channel) => new()
        {
            ConversationId = EntityId.From(id),
            TenantId = new TenantId(Tenant),
            ContactId = contactId,
            Channel = channel,
            State = ConversationState.Active,
            CreatedAt = Now,
        };

        /// <summary>
        /// Drives the end source for the end of <paramref name="conversationId"/>: a digital conversation's transition
        /// into <paramref name="state"/>, or, for a call (<c>WrapUp</c>), the survey step of its caller, which pushes the
        /// voice signal with the persisted caller leg (csat-reaches-the-customer task 2.3). Returns the one signal.
        /// </summary>
        public async Task<CsatConversationEndedSignal> EndAsync(string conversationId, ConversationState state)
        {
            if (state == ConversationState.WrapUp)
            {
                var call = await Conversations.GetByIdAsync(new TenantId(Tenant), EntityId.From(conversationId), CancellationToken.None);
                await _endSource.PushVoiceSignalAsync(call!, customerChannel: null, CancellationToken.None);
            }
            else
            {
                await _endSource.HandleClosedAsync(
                    new ConversationStateChangedEvent(Tenant, conversationId, nameof(ConversationState.WrapUp), state.ToString()),
                    CancellationToken.None);
            }

            return _signals.Should().ContainSingle().Subject;
        }

        /// <summary>
        /// Drives the close of a digital conversation and returns once the close handler has returned, the point at
        /// which its signal, if any, has been pushed (csat-email-reply-secret-is-required task 3.1).
        /// </summary>
        public Task CloseAsync(string conversationId) => _endSource.HandleClosedAsync(
            new ConversationStateChangedEvent(Tenant, conversationId, nameof(ConversationState.WrapUp), nameof(ConversationState.Closed)),
            CancellationToken.None);

        public IReadOnlyList<CsatConversationEndedSignal> Signals => _signals;

        /// <summary>Every warning naming the email reply secret's setting.</summary>
        public IReadOnlyList<CapturedLogRecord> SecretWarnings() =>
            [.. _logs.Records.Where(r => r.Level == LogLevel.Warning
                && r.Message.Contains(CsatEmailReplyTokenSecret.SettingName, StringComparison.Ordinal))];

        /// <summary>Every record of the end source's fallback line.</summary>
        public IReadOnlyList<CapturedLogRecord> FallbackLogs() =>
            [.. _logs.Records.Where(r => r.Category.EndsWith(nameof(CsatConversationEndSource), StringComparison.Ordinal)
                && r.Message.Contains("falls back", StringComparison.Ordinal))];

        public void Dispose()
        {
            _tap.Dispose();
            _endSource.Dispose();
            _bus.Dispose();
            _loggerFactory.Dispose();
            _services.Dispose();
        }
    }
}
