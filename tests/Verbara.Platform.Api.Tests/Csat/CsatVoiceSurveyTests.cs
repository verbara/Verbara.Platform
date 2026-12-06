using System.Diagnostics.Metrics;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Verbara.Platform.Api.Health;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Queues;
using Verbara.Platform.Routing.Inbound;
using Verbara.Platform.Typification.Resolution;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Events;
using Verbara.Sdk.Pro.Cluster.Leadership;
using Verbara.Sdk.Pro.CsatRunner.Contracts;

// CA2012: NSubstitute records ValueTask-returning calls for `.Returns(...)` matching (mock setup, not a real bug).
#pragma warning disable CA2012

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// csat-reaches-the-customer task 2.4: Platform's <see cref="ICsatVoiceSurvey"/> (<see cref="CsatVoiceSurvey"/>) drives
/// the caller the <c>csat</c> arm parked in <c>Stasis(verbara,csat,…)</c> over ARI. Spec "A caller is never held without
/// a survey" (sampled out, Pro never answers), the Platform half of "Voice survey plays an audible localized prompt"
/// (the prompt with <c>lang</c>, the first digit <c>1</c>..<c>5</c>, the silence window, a failed playback) and
/// <c>fixtures/csat-voice-survey.v1.json</c> (request, outcomes and release as Pro hands them over). The ARI client is a
/// substitute; time is a <see cref="FakeTimeProvider"/>.
/// </summary>
public sealed class CsatVoiceSurveyTests : IDisposable
{
    // fixtures/csat-voice-survey.v1.json
    private const string Tenant = "ten-42";
    private const string ConversationId = "conv-8f2a1c4e";
    private const string CallerChannel = "PJSIP/t-7f3a-0000002a";
    private const string CallerChannelId = "1733400000.42";
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(T0);
    private readonly IAriClient _client = Substitute.For<IAriClient>();
    private readonly IAriChannelsResource _channels = Substitute.For<IAriChannelsResource>();
    private readonly ServiceProvider _metrics;
    private readonly MeterListener _listener = new();
    private readonly CsatVoiceSurvey _survey;
    private long _watchdogCount;
    private string? _playbackId;

    public CsatVoiceSurveyTests()
    {
        _client.Channels.Returns(_channels);
        _channels.PlayAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                _playbackId = ci.ArgAt<string?>(5);
                return new ValueTask<AriPlayback>(new AriPlayback
                {
                    Id = _playbackId ?? "", State = "queued", TargetUri = "channel:" + CallerChannelId,
                });
            });

        _metrics = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = _metrics.GetRequiredService<IMeterFactory>();
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && instrument.Meter.Name == VoiceConversationBridge.MeterName
                && instrument.Name == "csat.voice.watchdog_hangups")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _watchdogCount, value));
        _listener.Start();

        _survey = new CsatVoiceSurvey(NullLogger<CsatVoiceSurvey>.Instance, options: null, _time, meterFactory);
    }

    public void Dispose()
    {
        _survey.Dispose();
        _listener.Dispose();
        _metrics.Dispose();
    }

    private static CsatVoiceSurveyRequest Request(string locale = "es-419", string channel = CallerChannel) => new()
    {
        TenantId = Tenant,
        ConversationId = ConversationId,
        CustomerChannel = channel,
        QueueName = "support-tier1",
        Locale = locale,
        SurveyId = "srv-csat-v1",
        QuestionId = "csat-rating-v1",
        SurveyResponseId = "sr-01JF3Q7Z9K",
    };

    private static CsatVoiceSurveyRelease Release(string reason) => new()
    {
        TenantId = Tenant, ConversationId = ConversationId, CustomerChannel = CallerChannel, Reason = reason,
    };

    /// <summary>Parks the caller and arms its watchdog, as the csat arm does once its entry decided to survey.</summary>
    private void Park()
    {
        _survey.Park(_client, CallerChannelId, CallerChannel);
        _survey.ArmWatchdog(CallerChannel);
    }

    private static AriChannel Caller => new() { Id = CallerChannelId, Name = CallerChannel };

    private PlaybackFinishedEvent Finished(string state) => new()
    {
        Type = "PlaybackFinished",
        Playback = new AriPlayback { Id = _playbackId!, State = state, TargetUri = "channel:" + CallerChannelId },
    };

    private static ChannelDtmfReceivedEvent Digit(string digit) =>
        new() { Type = "ChannelDtmfReceived", Channel = Caller, Digit = digit };

    private int Hangups() =>
        _channels.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IAriChannelsResource.HangupAsync));

    private static async Task<CsatVoiceSurveyOutcome> WithinAsync(ValueTask<CsatVoiceSurveyOutcome> run)
    {
        var task = run.AsTask();
        (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(task, "the survey ends without more fake time"); // fence-allow: GUARD-TIMEOUT — real-time bound on a run that needs no fake time
        return await task;
    }

    /// <summary>Advances the fake clock in 250 ms steps until <paramref name="task"/> ends; returns the fake time spent.</summary>
    private async Task<TimeSpan> AdvanceUntilAsync(Task task, TimeSpan limit)
    {
        var spent = TimeSpan.Zero;
        while (!task.IsCompleted && spent <= limit)
        {
            await Task.WhenAny(task, Task.Delay(10)); // fence-allow: LOOP-DRIVER — lets the survey reach its next fake-clock wait
            if (task.IsCompleted)
                break;
            _time.Advance(TimeSpan.FromMilliseconds(250));
            spent += TimeSpan.FromMilliseconds(250);
        }

        task.IsCompleted.Should().BeTrue("the survey ends within {0}", limit);
        return spent;
    }

    [Theory]
    [InlineData("es-419", "es")]
    [InlineData("pt-BR", "pt")]
    [InlineData("en-US", "en")]
    [InlineData("fr-FR", "en")]
    [InlineData("", "en")]
    public void LanguageOf_ShouldMapTheLocaleToItsAsteriskDirectory_WhenGivenALocale(string locale, string expected) =>
        CsatVoiceSurvey.LanguageOf(locale).Should().Be(expected);

    [Fact]
    public async Task RunAsync_ShouldPlayThePromptInSpanishAndReturnRated4ThenHangUp_WhenTheCallerPresses4()
    {
        Park();

        var run = _survey.RunAsync(Request(locale: "es-419"));
        _survey.OnAriEvent(Finished("done"));
        _survey.OnAriEvent(Digit("4"));
        var outcome = await WithinAsync(run);

        outcome.Should().BeEquivalentTo(new CsatVoiceSurveyOutcome { Status = CsatVoiceSurveyStatus.Rated, Rating = 4 });
        await _channels.Received(1).PlayAsync(
            CallerChannelId, "sound:csat/rate", "es", Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        Hangups().Should().Be(1, "the leg hangs up after the rating");
        await _channels.Received(1).HangupAsync(CallerChannelId, Arg.Any<CancellationToken>());
        _survey.IsParked(CallerChannel).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_ShouldTakeTheFirstDigitIn1To5_WhenOtherDigitsComeFirst()
    {
        Park();

        var run = _survey.RunAsync(Request());
        foreach (var digit in new[] { "9", "0", "#", "*", "6", "3", "5" })
            _survey.OnAriEvent(Digit(digit));
        var outcome = await WithinAsync(run);

        outcome.Status.Should().Be(CsatVoiceSurveyStatus.Rated);
        outcome.Rating.Should().Be(3);
    }

    [Fact]
    public async Task RunAsync_ShouldReturnTimedOutAndHangUpOnce_WhenNoDigitArrivesWithinTheWindowAfterThePrompt()
    {
        Park();

        var run = _survey.RunAsync(Request()).AsTask();
        _survey.OnAriEvent(Finished("done"));
        var spent = await AdvanceUntilAsync(run, TimeSpan.FromSeconds(15));

        (await run).Status.Should().Be(CsatVoiceSurveyStatus.TimedOut);
        (await run).Rating.Should().BeNull();
        spent.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(10), "the digit window is Pro's DtmfCollectionTimeout, 10 s");
        Hangups().Should().Be(1);
    }

    [Fact]
    public async Task RunAsync_ShouldReturnPromptFailedAndHangUpAtOnce_WhenThePlaybackFinishesFailed()
    {
        Park();

        var run = _survey.RunAsync(Request());
        _survey.OnAriEvent(new PlaybackStartedEvent
        {
            Type = "PlaybackStarted",
            Playback = new AriPlayback { Id = _playbackId!, State = "playing", TargetUri = "channel:" + CallerChannelId },
        });
        _survey.OnAriEvent(Finished("failed"));
        var outcome = await WithinAsync(run);

        outcome.Status.Should().Be(CsatVoiceSurveyStatus.PromptFailed, "the handler decides on PlaybackFinished.state (cell 0.6)");
        Hangups().Should().Be(1, "the leg hangs up without waiting the DTMF window");
        _time.GetUtcNow().Should().Be(T0, "no fake time passed: the window was never waited");
    }

    [Fact]
    public async Task RunAsync_ShouldReturnPromptFailedAndHangUp_WhenThePlayRequestFails()
    {
        Park();
        _channels.PlayAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("404 sound not found"));

        var outcome = await WithinAsync(_survey.RunAsync(Request()));

        outcome.Status.Should().Be(CsatVoiceSurveyStatus.PromptFailed);
        Hangups().Should().Be(1);
    }

    [Fact]
    public async Task RunAsync_ShouldReturnCallerGoneWithoutHangingUp_WhenTheCallerHangsUpDuringTheWindow()
    {
        Park();

        var run = _survey.RunAsync(Request());
        _survey.OnAriEvent(Finished("done"));
        _survey.OnAriEvent(new StasisEndEvent { Type = "StasisEnd", Channel = Caller });
        var outcome = await WithinAsync(run);

        outcome.Status.Should().Be(CsatVoiceSurveyStatus.CallerGone);
        Hangups().Should().Be(0, "the caller is already gone");
    }

    [Fact]
    public async Task RunAsync_ShouldBeRefusedWithNoAriRequest_WhenNoCallerWithThatChannelIsParked()
    {
        var outcome = await WithinAsync(_survey.RunAsync(Request()));

        outcome.Should().BeEquivalentTo(new CsatVoiceSurveyOutcome { Status = CsatVoiceSurveyStatus.Refused });
        _channels.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_ShouldBeRefused_WhenTheCallerHungUpWhileParked()
    {
        Park();
        _survey.OnAriEvent(new ChannelDestroyedEvent { Type = "ChannelDestroyed", Channel = Caller });

        var outcome = await WithinAsync(_survey.RunAsync(Request()));

        outcome.Status.Should().Be(CsatVoiceSurveyStatus.Refused);
        _channels.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(CsatVoiceSurveyReleaseReasons.NotSampled)]
    [InlineData(CsatVoiceSurveyReleaseReasons.NoSurvey)]
    [InlineData(CsatVoiceSurveyReleaseReasons.OtherChannel)]
    [InlineData(CsatVoiceSurveyReleaseReasons.Error)]
    public async Task ReleaseAsync_ShouldHangUpAtOnceAndNeverPlay_WhenProReleasesAParkedCaller(string reason)
    {
        Park();

        await _survey.ReleaseAsync(Release(reason));

        Hangups().Should().Be(1, "the caller is hung up at once ({0})", reason);
        await _channels.DidNotReceiveWithAnyArgs().PlayAsync(default!, default!);
        _time.Advance(TimeSpan.FromSeconds(10));
        Hangups().Should().Be(1, "the watchdog does not hang up a released caller again");
        Interlocked.Read(ref _watchdogCount).Should().Be(0);
    }

    [Fact]
    public async Task ReleaseAsync_ShouldDoNothing_WhenCalledASecondTime()
    {
        Park();

        await _survey.ReleaseAsync(Release(CsatVoiceSurveyReleaseReasons.NotSampled));
        await _survey.ReleaseAsync(Release(CsatVoiceSurveyReleaseReasons.NotSampled));

        Hangups().Should().Be(1);
    }

    [Fact]
    public async Task ReleaseAsync_ShouldDoNothing_WhenTheCallerAlreadyHungUp()
    {
        Park();
        _survey.OnAriEvent(new StasisEndEvent { Type = "StasisEnd", Channel = Caller });

        await _survey.ReleaseAsync(Release(CsatVoiceSurveyReleaseReasons.NotSampled));

        _channels.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ReleaseAsync_ShouldNotThrow_WhenTheHangupRequestFails()
    {
        Park();
        _channels.HangupAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("404 channel not found"));

        var release = async () => await _survey.ReleaseAsync(Release(CsatVoiceSurveyReleaseReasons.NoSurvey));

        await release.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Watchdog_ShouldHangUpOnceAndCountOnce_WhenNeitherRunNorReleaseArrivesWithinTheWindow()
    {
        Park();

        _time.Advance(CsatVoiceSurvey.WatchdogWindow - TimeSpan.FromMilliseconds(1));
        Hangups().Should().Be(0, "the window has not ended");
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await WaitForAsync(() => Hangups() == 1);

        Interlocked.Read(ref _watchdogCount).Should().Be(1);
        _survey.IsParked(CallerChannel).Should().BeFalse();
        (await WithinAsync(_survey.RunAsync(Request()))).Status.Should().Be(CsatVoiceSurveyStatus.Refused, "a late run finds no caller");
        await _survey.ReleaseAsync(Release(CsatVoiceSurveyReleaseReasons.NotSampled));
        Hangups().Should().Be(1, "a late release does nothing");
    }

    [Fact]
    public async Task Watchdog_ShouldNotHangUp_WhenTheSurveyRunsPastTheWindow()
    {
        Park();

        var run = _survey.RunAsync(Request()).AsTask();
        _time.Advance(CsatVoiceSurvey.WatchdogWindow + TimeSpan.FromSeconds(1));
        Hangups().Should().Be(0, "a running survey owns the caller");
        _survey.OnAriEvent(Digit("5"));

        (await run).Rating.Should().Be(5);
        Hangups().Should().Be(1);
        Interlocked.Read(ref _watchdogCount).Should().Be(0);
    }

    [Fact]
    public async Task Unpark_ShouldReturnFalse_WhenARunningSurveyOwnsTheCaller()
    {
        Park();
        var run = _survey.RunAsync(Request()).AsTask();

        _survey.Unpark(CallerChannel).Should().BeFalse("the survey acts on the caller, not the arm");

        _survey.OnAriEvent(Digit("1"));
        (await run).Rating.Should().Be(1);
        Hangups().Should().Be(1);
    }

    [Fact]
    public void Unpark_ShouldTakeTheCallerBackAndStopItsWatchdog_WhenNothingActedOnItYet()
    {
        Park();

        _survey.Unpark(CallerChannel).Should().BeTrue();
        _time.Advance(TimeSpan.FromSeconds(10));

        Hangups().Should().Be(0, "the arm acts on the caller, not the watchdog");
        _survey.IsParked(CallerChannel).Should().BeFalse();
    }

    // ─── Through the consumer: the csat arm parks, the ARI pump routes the channel's events ───────────────────────

    [Fact]
    public async Task HandleCsatStart_ShouldParkTheCallerAndRouteItsAriEvents_WhenTheEntrySurveysIt()
    {
        var (consumer, observer) = await ConnectedConsumerAsync(CsatVoiceEntryDecision.Surveyed);
        using var _ = consumer;

        observer.OnNext(CsatStart());
        await WaitForAsync(() => _survey.IsParked(CallerChannel));
        var run = _survey.RunAsync(Request(locale: "pt-BR")).AsTask();
        observer.OnNext(Finished("done"));
        observer.OnNext(Digit("2"));

        (await run).Should().BeEquivalentTo(new CsatVoiceSurveyOutcome { Status = CsatVoiceSurveyStatus.Rated, Rating = 2 });
        await _channels.Received(1).PlayAsync(
            CallerChannelId, "sound:csat/rate", "pt", Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        Hangups().Should().Be(1);
    }

    [Fact]
    public async Task HandleCsatStart_ShouldHangUpOnceAndLeaveNothingParked_WhenTheEntryDecidesNotToSurvey()
    {
        var (consumer, observer) = await ConnectedConsumerAsync(CsatVoiceEntryDecision.HangUp);
        using var _ = consumer;

        observer.OnNext(CsatStart());
        await WaitForAsync(() => Hangups() == 1);
        _time.Advance(TimeSpan.FromSeconds(10));

        Hangups().Should().Be(1, "the watchdog of an unparked caller does not fire");
        _survey.IsParked(CallerChannel).Should().BeFalse();
        Interlocked.Read(ref _watchdogCount).Should().Be(0);
    }

    // ─── Verifier P3: the watchdog runs only after the entry decided to survey ─────────────────────────────────────

    /// <summary>
    /// Verifier P3: the entry (agent-leg wait and wrap-up) outlasts the watchdog window and its verdict is abnormal. The
    /// caller leaves Stasis by ARI <c>continue</c> so the dialplan's bare <c>Hangup()</c> keeps the agent leg's cause; a
    /// watchdog hangup during the entry would end the call with cause 16 instead.
    /// </summary>
    [Fact]
    public async Task HandleCsatStart_ShouldContinueAndNeverHangUp_WhenTheEntryOutlastsTheWatchdogWindowWithAnAbnormalVerdict()
    {
        var entry = new GatedEntry();
        var (consumer, observer) = await ConnectedConsumerAsync(entry);
        using var _ = consumer;

        observer.OnNext(CsatStart());
        await entry.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _time.Advance(CsatVoiceSurvey.WatchdogWindow + TimeSpan.FromSeconds(5));
        entry.Decide(CsatVoiceEntryDecision.ContinueWithAgentCause);
        await WaitForAsync(() => Continues() == 1);

        Hangups().Should().Be(0, "no watchdog runs while the entry decides; the abnormal call keeps the agent leg's cause");
        Interlocked.Read(ref _watchdogCount).Should().Be(0);
        _survey.IsParked(CallerChannel).Should().BeFalse();
    }

    /// <summary>Verifier P3: the watchdog window starts when the entry decided to survey, not when the caller was parked.</summary>
    [Fact]
    public async Task HandleCsatStart_ShouldStartTheWatchdogWhenTheEntrySurveys_WhenTheEntryOutlastsTheWindow()
    {
        var entry = new GatedEntry();
        var (consumer, observer) = await ConnectedConsumerAsync(entry);
        using var _ = consumer;

        observer.OnNext(CsatStart());
        await entry.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _time.Advance(CsatVoiceSurvey.WatchdogWindow + TimeSpan.FromSeconds(5));
        Hangups().Should().Be(0, "the watchdog is not armed while the entry runs");
        entry.Decide(CsatVoiceEntryDecision.Surveyed);
        await entry.Returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => _survey.IsWatchdogArmed(CallerChannel));

        _time.Advance(CsatVoiceSurvey.WatchdogWindow - TimeSpan.FromMilliseconds(1));
        Hangups().Should().Be(0, "the window counts from the decision to survey");
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await WaitForAsync(() => Hangups() == 1);
        Interlocked.Read(ref _watchdogCount).Should().Be(1);
    }

    [Fact]
    public void Park_ShouldNotStartTheWatchdog_UntilItIsArmed()
    {
        _survey.Park(_client, CallerChannelId, CallerChannel);

        _time.Advance(CsatVoiceSurvey.WatchdogWindow + TimeSpan.FromSeconds(5));

        Hangups().Should().Be(0);
        _survey.IsParked(CallerChannel).Should().BeTrue("the caller waits for the arm's decision");
    }

    [Fact]
    public async Task ArmWatchdog_ShouldDoNothing_WhenARunAlreadyClaimedTheCaller()
    {
        _survey.Park(_client, CallerChannelId, CallerChannel);
        var run = _survey.RunAsync(Request()).AsTask();

        _survey.ArmWatchdog(CallerChannel);
        _time.Advance(CsatVoiceSurvey.WatchdogWindow + TimeSpan.FromSeconds(1));
        _survey.OnAriEvent(Digit("3"));

        (await run).Rating.Should().Be(3);
        Hangups().Should().Be(1, "only the survey hangs the caller up");
        Interlocked.Read(ref _watchdogCount).Should().Be(0);
    }

    private int Continues() =>
        _channels.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IAriChannelsResource.ContinueAsync));

    private static StasisStartEvent CsatStart() => new()
    {
        Type = "StasisStart",
        Application = "verbara",
        Args = ["csat", CallerChannelId],
        Channel = Caller,
    };

    private Task<(StasisInboundConsumer Consumer, IObserver<AriEvent> Observer)> ConnectedConsumerAsync(
        CsatVoiceEntryDecision decision) => ConnectedConsumerAsync(new FixedEntry(decision));

    private async Task<(StasisInboundConsumer Consumer, IObserver<AriEvent> Observer)> ConnectedConsumerAsync(
        ICsatVoiceEntry entry)
    {
        _channels.GetVariableAsync(Arg.Any<string>(), "TENANT_ID", Arg.Any<CancellationToken>())
            .Returns(new AriVariable { Value = Tenant });
        IObserver<AriEvent>? observer = null;
        _client.Subscribe(Arg.Any<IObserver<AriEvent>>()).Returns(ci =>
        {
            observer = ci.Arg<IObserver<AriEvent>>();
            return Substitute.For<IDisposable>();
        });
        var factory = Substitute.For<IAriClientFactory>();
        factory.Create(Arg.Any<AriClientOptions>()).Returns(_client);
        var leader = Substitute.For<IClusterLeader>();
        leader.IsLeader.Returns(true);
        leader.Resource.Returns(VoiceLeaderResources.Inbound);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Asterisk:Ari:BaseUrl"] = "http://asterisk:8088",
            ["Asterisk:Ari:Username"] = "verbara",
            ["Asterisk:Ari:Password"] = "secret",
            ["Asterisk:Ari:Application"] = "verbara",
        }).Build();
        var consumer = new StasisInboundConsumer(
            factory, leader, Substitute.For<IDidRouteStore>(), Substitute.For<IQueueStore>(),
            Substitute.For<IReasonHintResolver>(), Substitute.For<IServiceHeartbeat>(), config,
            NullLogger<StasisInboundConsumer>.Instance, _time, meterFactory: null, campaigns: null,
            csatEntry: entry, csatSurvey: _survey);
        await consumer.EvaluateLeadershipAsync(CancellationToken.None);
        observer.Should().NotBeNull("the leader subscribes its ARI connection");
        return (consumer, observer!);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(5); // fence-allow: LOOP-DRIVER — poll pacing for the fire-and-forget csat handler
        condition().Should().BeTrue("the condition holds within 5 s");
    }

    /// <summary>An entry that blocks until the test decides, as a slow agent-leg wait and wrap-up would.</summary>
    private sealed class GatedEntry : ICsatVoiceEntry
    {
        private readonly TaskCompletionSource<CsatVoiceEntryDecision> _decision =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Decide(CsatVoiceEntryDecision decision) => _decision.TrySetResult(decision);

        public async Task<CsatVoiceEntryDecision> EnterAsync(CsatVoiceEntryRequest request, CancellationToken ct)
        {
            Entered.TrySetResult();
            var decision = await _decision.Task.ConfigureAwait(false);
            Returned.TrySetResult();
            return decision;
        }
    }

    /// <summary>An entry that decides at once, with no wrap-up (the bridge's part is covered by CsatVoiceEntryTests).</summary>
    private sealed class FixedEntry(CsatVoiceEntryDecision decision) : ICsatVoiceEntry
    {
        public Task<CsatVoiceEntryDecision> EnterAsync(CsatVoiceEntryRequest request, CancellationToken ct) =>
            Task.FromResult(decision);
    }
}
