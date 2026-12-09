using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Conversations;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Surveys;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.CsatRunner.Engine;
using Verbara.Sdk.Pro.Licensing;

// CA2012: NSubstitute records ValueTask-returning calls for `.Returns(...)` matching (mock setup, not a real bug).
#pragma warning disable CA2012

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 2.3, producer to release: the voice signal the survey step pushes
/// (<see cref="CsatConversationEndSource.PushVoiceSignalAsync"/>) reaches the Pro dev pack's REAL
/// <see cref="CsatRunnerOrchestrator"/> in the composed Program.cs graph, which runs or releases the parked caller
/// through the host's <see cref="ICsatVoiceSurvey"/>: a recording double, or Platform's own <see cref="CsatVoiceSurvey"/>
/// (task 2.4) over a substitute ARI client, which proves the caller is hung up at once, before the watchdog window ends.
/// Spec scenarios "No active survey releases the caller at once", "Sampled out" of "A caller is never held without a
/// survey" and the voice scenarios of "Survey recipient follows the effective channel" (audit round 3, F1).
/// </summary>
public sealed class CsatVoiceSignalToReleaseTests : IClassFixture<UnifiedPlatformApiFactory>
{
    private const string CallerChannel = "PJSIP/t-7f3a-0000002a";
    private const string CallerNumber = "+5215550100";

    /// <summary>The email reply secret (32+ bytes) an email-dispatching host needs; no other value stands in for it.</summary>
    internal const string EmailReplySecret = "csat-email-reply-secret-0123456789abcdef";

    private readonly UnifiedPlatformApiFactory _factory;

    public CsatVoiceSignalToReleaseTests(UnifiedPlatformApiFactory factory) => _factory = factory;

    [Fact]
    public async Task PushVoiceSignalAsync_ShouldBeReleasedWithNoSurvey_WhenTheTenantHasNoActiveCsatSurvey()
    {
        using var rig = await Rig.CreateAsync(_factory, preferredChannel: null, activeSurvey: false, email: null);

        await rig.PushAsync();

        var release = await rig.SingleReleaseAsync();
        Assert.Equal(CsatVoiceSurveyReleaseReasons.NoSurvey, release.Reason);
        Assert.Equal(CallerChannel, release.CustomerChannel);
        Assert.Equal(rig.ConversationId.Value, release.ConversationId);
        Assert.Empty(rig.Runs);
    }

    [Theory]
    [InlineData(false, 100)] // no active survey → no-survey
    [InlineData(true, 0)] // sampled out → not-sampled
    public async Task PushVoiceSignalAsync_ShouldHangTheParkedCallerUpBeforeTheWatchdogWindow_WhenProReleasesIt(
        bool activeSurvey, int samplingRatePercent)
    {
        using var rig = await Rig.CreateAsync(
            _factory, preferredChannel: null, activeSurvey, email: null, samplingRatePercent, platformSurvey: true);
        var channels = Substitute.For<Verbara.Sdk.IAriChannelsResource>();
        var client = Substitute.For<Verbara.Sdk.IAriClient>();
        client.Channels.Returns(channels);
        var hungUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channels.HangupAsync("1733400000.42", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            hungUp.TrySetResult();
            return ValueTask.CompletedTask;
        });
        var survey = rig.PlatformSurvey;
        var started = System.Diagnostics.Stopwatch.StartNew();
        survey.Park(client, "1733400000.42", CallerChannel);

        await rig.PushAsync();

        (await Task.WhenAny(hungUp.Task, Task.Delay(CsatVoiceSurvey.WatchdogWindow))).Should().BeSameAs(hungUp.Task, "Pro's release hangs the caller up before the watchdog window ends"); // fence-allow: GUARD-TIMEOUT — the watchdog window is the bound under test
        started.Elapsed.Should().BeLessThan(CsatVoiceSurvey.WatchdogWindow);
        await channels.DidNotReceiveWithAnyArgs().PlayAsync(default!, default!);
        survey.IsParked(CallerChannel).Should().BeFalse();
    }

    [Fact]
    public async Task PushVoiceSignalAsync_ShouldReleaseWithOtherChannelAndEmailTheAddress_WhenTheCallIsPreferredToEmail()
    {
        using var rig = await Rig.CreateAsync(_factory, preferredChannel: "email", activeSurvey: true, email: "customer@example.com");

        await rig.PushAsync();

        var release = await rig.SingleReleaseAsync();
        Assert.Equal(CsatVoiceSurveyReleaseReasons.OtherChannel, release.Reason);
        var sent = await rig.SingleEmailAsync();
        Assert.Equal("customer@example.com", sent.RecipientAddress);
        Assert.NotEqual(CallerNumber, sent.RecipientAddress);
        Assert.Empty(rig.Runs);
    }

    [Fact]
    public async Task PushVoiceSignalAsync_ShouldRunTheVoiceSurvey_WhenTheCallIsPreferredToEmailButTheContactHasNoEmail()
    {
        using var rig = await Rig.CreateAsync(_factory, preferredChannel: "email", activeSurvey: true, email: null);

        await rig.PushAsync();

        var run = await rig.SingleRunAsync();
        Assert.Equal(CallerChannel, run.CustomerChannel);
        Assert.Empty(rig.Releases);
        Assert.Empty(rig.Emails);
    }

    // csat-email-reply-secret-is-required task 3.1: without a usable email reply secret, email does not qualify, so a
    // call preferred to email is surveyed by voice and its caller is not released to another channel.
    [Fact]
    public async Task PushVoiceSignalAsync_ShouldRunTheVoiceSurvey_WhenTheCallIsPreferredToEmailWithoutAUsableReplySecret()
    {
        using var rig = await Rig.CreateAsync(
            _factory, preferredChannel: "email", activeSurvey: true, email: "customer@example.com", emailReplySecret: null);

        (await rig.PushAsync()).Should().BeTrue("the call is still surveyed, by voice");

        var run = await rig.SingleRunAsync();
        Assert.Equal(CallerChannel, run.CustomerChannel);
        Assert.Empty(rig.Releases);
        Assert.Empty(rig.Emails);
    }

    /// <summary>The composed host with a recording voice survey and email dispatcher, the license allowed, and one seeded call.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly IServiceProvider _sp;
        private readonly CsatRunnerOrchestrator _orchestrator;
        private readonly Conversation _conversation;

        private Rig(IServiceProvider sp, Conversation conversation, RecordingVoiceSurvey survey, List<CsatEmailRequest> emails)
        {
            PlatformSurvey = sp.GetRequiredService<CsatVoiceSurvey>();
            _sp = sp;
            _conversation = conversation;
            Survey = survey;
            Emails = emails;
            _orchestrator = sp.GetRequiredService<CsatRunnerOrchestrator>();
        }

        public RecordingVoiceSurvey Survey { get; }

        /// <summary>The host's own survey (task 2.4); it is the registered seam only when the rig was built with it.</summary>
        public CsatVoiceSurvey PlatformSurvey { get; }

        public List<CsatEmailRequest> Emails { get; }

        public EntityId ConversationId => _conversation.ConversationId;

        public IReadOnlyList<CsatVoiceSurveyRequest> Runs => Survey.Runs;

        public IReadOnlyList<CsatVoiceSurveyRelease> Releases => Survey.Releases;

        public static async Task<Rig> CreateAsync(
            UnifiedPlatformApiFactory factory, string? preferredChannel, bool activeSurvey, string? email,
            int samplingRatePercent = 100, bool platformSurvey = false, string? emailReplySecret = EmailReplySecret)
        {
            var survey = new RecordingVoiceSurvey();
            var emails = new List<CsatEmailRequest>();
            var dispatcher = Substitute.For<ICsatEmailDispatcher>();
            dispatcher.SendAsync(Arg.Any<CsatEmailRequest>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                lock (emails)
                    emails.Add(ci.Arg<CsatEmailRequest>());
                return ValueTask.CompletedTask;
            });
            var licenseGuard = Substitute.For<ILicenseGuard>();
            licenseGuard.CanExecuteAsync(Arg.Any<LicenseFeature>(), Arg.Any<CancellationToken>())
                .Returns(new LicenseGuardResult(true, null));

            var host = factory.WithWebHostBuilder(builder =>
            {
                if (emailReplySecret is not null)
                    builder.UseSetting("Csat:Email:TokenSigningSecret", emailReplySecret);
                builder.ConfigureServices(services =>
                {
                    Replace<ILicenseGuard>(services, licenseGuard);
                    Replace<ICsatEmailDispatcher>(services, dispatcher);
                    if (!platformSurvey)
                        Replace<ICsatVoiceSurvey>(services, survey);
                    // The email body is not under test: a fixed template keeps the dispatch off the template store.
                    Replace<ICsatTemplateProvider>(services, new FixedTemplateProvider());
                });
            });
            var sp = host.Services;

            // Each derived host has its own in-memory stores; an active survey seeded by the host is removed first.
            var tenant = new TenantId(UnifiedPlatformApiFactory.TestTenantId);
            var queueId = EntityId.New();
            var contactId = EntityId.New();
            var ct = CancellationToken.None;
            await sp.GetRequiredService<IQueueStore>().SaveAsync(new Queue
            {
                QueueId = queueId,
                TenantId = tenant,
                Name = "support-tier1-" + queueId.Value[..8],
                Csat = new CsatConfig(Enabled: true, PreferredChannel: preferredChannel, PromptTemplateId: null, SamplingRatePercent: samplingRatePercent),
                CreatedAt = DateTimeOffset.UtcNow,
            }, ct);
            var surveys = sp.GetRequiredService<ISurveyStore>();
            foreach (var active in await surveys.GetActiveAsync(tenant, ct))
                await surveys.DeleteAsync(tenant, active.SurveyId, ct);
            if (activeSurvey)
            {
                await surveys.SaveAsync(new Survey
                {
                    SurveyId = EntityId.New(),
                    TenantId = tenant,
                    Name = "Customer Satisfaction",
                    Type = SurveyType.Csat,
                    Questions = [],
                }, ct);
            }

            var contact = new Contact { ContactId = contactId, TenantId = tenant, PreferredLanguage = "es-419", CreatedAt = DateTimeOffset.UtcNow };
            contact.AddAddress(new ChannelAddress(ChannelType.Voice, CallerNumber));
            if (email is not null)
                contact.AddAddress(new ChannelAddress(ChannelType.Email, email));
            await sp.GetRequiredService<IContactStore>().SaveAsync(contact, ct);

            var conversation = new Conversation
            {
                ConversationId = EntityId.New(),
                TenantId = tenant,
                ContactId = contactId,
                Channel = ChannelType.Voice,
                State = ConversationState.WrapUp,
                Owner = ConversationOwner.ForAgent(EntityId.New()),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            conversation.SetMetadata(CsatQueueResolver.VoiceStampKey, queueId.Value);
            conversation.SetMetadata("customerChannel", CallerChannel);
            await sp.GetRequiredService<IConversationStore>().SaveAsync(conversation, ct);

            var rig = new Rig(sp, conversation, survey, emails);
            await rig._orchestrator.StartAsync(ct);
            await rig.WaitForOrchestratorSubscriptionAsync();
            return rig;
        }

        // The orchestrator subscribes to the end source after StartAsync returns (its ExecuteAsync runs on the pool), so
        // a push before that is lost. Bounded: a subscription that never comes fails here with its own message.
        private async Task WaitForOrchestratorSubscriptionAsync()
        {
            var subject = (System.Reactive.Subjects.Subject<CsatConversationEndedSignal>)
                _sp.GetRequiredService<CsatConversationEndSource>().Ended;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (!subject.HasObservers)
            {
                if (DateTimeOffset.UtcNow > deadline)
                    throw new TimeoutException("The orchestrator did not subscribe to the end source within 10 s.");
                await Task.Delay(10); // fence-allow: LOOP-DRIVER — bounded poll (10 s) on the orchestrator's pool-thread subscription
            }
        }

        private static void Replace<T>(IServiceCollection services, T instance)
            where T : class
        {
            foreach (var d in services.Where(d => d.ServiceType == typeof(T)).ToList())
                services.Remove(d);
            services.AddSingleton(instance);
        }

        public Task<bool> PushAsync() =>
            _sp.GetRequiredService<CsatConversationEndSource>().PushVoiceSignalAsync(_conversation, CallerChannel, CancellationToken.None);

        public async Task<CsatVoiceSurveyRelease> SingleReleaseAsync()
        {
            await WaitUntilAsync(() => Survey.Releases.Count > 0);
            return Assert.Single(Survey.Releases);
        }

        public async Task<CsatVoiceSurveyRequest> SingleRunAsync()
        {
            await WaitUntilAsync(() => Survey.Runs.Count > 0);
            return Assert.Single(Survey.Runs);
        }

        public async Task<CsatEmailRequest> SingleEmailAsync()
        {
            await WaitUntilAsync(() => { lock (Emails) return Emails.Count > 0; });
            lock (Emails)
                return Assert.Single(Emails);
        }

        private static async Task WaitUntilAsync(Func<bool> predicate)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (!predicate())
            {
                if (DateTimeOffset.UtcNow > deadline)
                    throw new TimeoutException("The orchestrator's routing produced no outcome within 10 s.");
                await Task.Delay(25); // fence-allow: LOOP-DRIVER — poll pacing for the orchestrator's fire-and-forget routing
            }
        }

        public void Dispose() => _orchestrator.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    private sealed class FixedTemplateProvider : ICsatTemplateProvider
    {
        public ValueTask<CsatTemplate?> GetTemplateAsync(string tenantId, string channel, string locale, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CsatTemplate?>(new CsatTemplate
            {
                Subject = "How did we do?", Body = "Reply with a number from 1 to 5.", Locale = "en-US",
            });
    }

    /// <summary>Records the calls Pro makes on the host's voice survey seam; a run ends TimedOut.</summary>
    private sealed class RecordingVoiceSurvey : ICsatVoiceSurvey
    {
        private readonly List<CsatVoiceSurveyRequest> _runs = [];
        private readonly List<CsatVoiceSurveyRelease> _releases = [];

        public IReadOnlyList<CsatVoiceSurveyRequest> Runs
        {
            get { lock (_runs) return [.. _runs]; }
        }

        public IReadOnlyList<CsatVoiceSurveyRelease> Releases
        {
            get { lock (_releases) return [.. _releases]; }
        }

        public ValueTask<CsatVoiceSurveyOutcome> RunAsync(CsatVoiceSurveyRequest request, CancellationToken cancellationToken = default)
        {
            lock (_runs)
                _runs.Add(request);
            return ValueTask.FromResult(new CsatVoiceSurveyOutcome { Status = CsatVoiceSurveyStatus.TimedOut });
        }

        public ValueTask ReleaseAsync(CsatVoiceSurveyRelease release, CancellationToken cancellationToken = default)
        {
            lock (_releases)
                _releases.Add(release);
            return ValueTask.CompletedTask;
        }
    }
}
