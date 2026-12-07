using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Events;
using Verbara.Sdk.Pro.CsatRunner.Contracts;
using Verbara.Sdk.Pro.CsatRunner.Options;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Platform's implementation of Pro's <see cref="ICsatVoiceSurvey"/> (csat-reaches-the-customer, design D-voice-driver
/// and D-prompt; spec "A caller is never held without a survey", "Voice survey plays an audible localized prompt"). The
/// <c>csat</c> arm of <see cref="StasisInboundConsumer"/> parks each caller that enters
/// <c>Stasis(verbara,csat,…)</c> here (<see cref="Park"/>) before it pushes the end signal, so Pro can address the
/// caller by its channel name (<see cref="CsatVoiceSurveyRequest.CustomerChannel"/>). Exactly one of four paths then
/// acts on a parked caller, whichever claims it first:
/// <list type="bullet">
/// <item><see cref="RunAsync"/>: plays <see cref="PromptMedia"/> with ARI <c>lang</c> from the locale, takes the first
/// ARI DTMF digit <c>1</c>..<c>5</c>, hangs the caller up and returns the outcome.</item>
/// <item><see cref="ReleaseAsync"/>: hangs the caller up at once.</item>
/// <item>The watchdog: when neither arrives within <see cref="WatchdogWindow"/> of the moment the <c>csat</c> arm
/// decided to survey the caller (<see cref="ArmWatchdog"/>), it hangs the caller up, logs one warning and counts
/// <c>csat.voice.watchdog_hangups</c>. It is not armed while the arm still waits on the agent leg's verdict and runs
/// the wrap-up: a hangup then would end a call whose verdict may be abnormal with cause 16 instead of the agent leg's.</item>
/// <item>The <c>csat</c> arm itself (<see cref="Unpark"/>), when its decision is not to survey.</item>
/// </list>
/// Every hangup is an ARI hangup with no reason; a failed request (the channel is gone) is logged and ignored. The
/// survey state lives on the pod whose ARI connection parked the caller: a request for a channel this pod did not park
/// returns <see cref="CsatVoiceSurveyStatus.Refused"/>, and the dialplan's <c>TIMEOUT(absolute)</c> bounds the call when
/// no pod drives it. ARI events of the parked channels reach <see cref="OnAriEvent"/> from the consumer's pump; it only
/// completes waits and never blocks.
/// </summary>
internal sealed partial class CsatVoiceSurvey : ICsatVoiceSurvey, IDisposable
{
    /// <summary>The shipped recording the survey plays (task 2.5 ships it for <c>en</c>, <c>es</c> and <c>pt</c>).</summary>
    public const string PromptMedia = "sound:csat/rate";

    /// <summary>How long a parked caller waits for Pro's <see cref="RunAsync"/> or <see cref="ReleaseAsync"/>.</summary>
    internal static readonly TimeSpan WatchdogWindow = TimeSpan.FromSeconds(5);

    /// <summary>The longest the survey waits for the prompt's <c>PlaybackFinished</c> before it opens the digit window anyway.</summary>
    internal static readonly TimeSpan PromptBound = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan DefaultDigitWindow = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, ParkedCaller> _byName = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ParkedCaller> _byChannelId = new(StringComparer.Ordinal);
    private readonly ILogger<CsatVoiceSurvey> _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _watchdogWindow;
    private readonly TimeSpan _digitWindow;
    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Counter<long> _watchdogHangups;

    /// <summary>Creates the survey driver of this pod's parked callers.</summary>
    /// <param name="logger">Logger.</param>
    /// <param name="options">Pro's CSAT options: the digit window is <c>Voice.DtmfCollectionTimeout</c> (10 s by default).</param>
    /// <param name="timeProvider">Clock of the watchdog, the prompt bound and the digit window.</param>
    /// <param name="meterFactory">Meter factory; the counter lives on <see cref="VoiceConversationBridge.MeterName"/>.</param>
    /// <param name="watchdogWindow">Overrides <see cref="WatchdogWindow"/> (tests).</param>
    public CsatVoiceSurvey(
        ILogger<CsatVoiceSurvey> logger,
        CsatRunnerOptions? options = null,
        TimeProvider? timeProvider = null,
        IMeterFactory? meterFactory = null,
        TimeSpan? watchdogWindow = null)
    {
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _watchdogWindow = watchdogWindow ?? WatchdogWindow;
        _digitWindow = options?.Voice.DtmfCollectionTimeout ?? DefaultDigitWindow;
        _ownsMeter = meterFactory is null;
        _meter = meterFactory is null
            ? new Meter(VoiceConversationBridge.MeterName)
            : meterFactory.Create(VoiceConversationBridge.MeterName);
        _watchdogHangups = _meter.CreateCounter<long>(
            "csat.voice.watchdog_hangups", unit: "{call}",
            description: "Callers parked in the CSAT survey step that Pro neither surveyed nor released within the watchdog window; hung up by Platform.");
    }

    /// <summary>
    /// Maps a BCP-47 locale to the Asterisk language directory of the prompt: <c>es-*</c> → <c>es</c>, <c>pt-*</c> →
    /// <c>pt</c>, anything else (<c>en-US</c>, unknown, empty) → <c>en</c> (design D-prompt).
    /// </summary>
    internal static string LanguageOf(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale))
            return "en";
        var primary = locale.Split('-', '_')[0];
        if (primary.Equals("es", StringComparison.OrdinalIgnoreCase))
            return "es";
        if (primary.Equals("pt", StringComparison.OrdinalIgnoreCase))
            return "pt";
        return "en";
    }

    /// <summary>
    /// Parks a caller that entered the survey step, before its end signal is pushed (Pro may run or release it before
    /// the <c>csat</c> arm returns). The watchdog is not started here: the arm starts it with <see cref="ArmWatchdog"/>
    /// once its decision is to survey the caller. A caller with no channel name cannot be addressed by Pro and is not
    /// parked.
    /// </summary>
    internal void Park(IAriClient client, string channelId, string channelName)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (string.IsNullOrEmpty(channelId) || string.IsNullOrEmpty(channelName))
            return;

        var parked = new ParkedCaller(client, channelId, channelName);
        if (_byName.TryGetValue(channelName, out var stale))
            Remove(stale);
        _byName[channelName] = parked;
        _byChannelId[channelId] = parked;
    }

    /// <summary>
    /// Starts the watchdog of a parked caller the <c>csat</c> arm decided to survey (its end signal was pushed): when
    /// neither <see cref="RunAsync"/> nor <see cref="ReleaseAsync"/> claims the caller within the window, the watchdog
    /// hangs it up. Does nothing for a caller that is not parked here or that a survey, a release or its own hangup
    /// already claimed.
    /// </summary>
    internal void ArmWatchdog(string channelName)
    {
        if (string.IsNullOrEmpty(channelName) || !_byName.TryGetValue(channelName, out var parked))
            return;
        parked.ArmWatchdog(() => _time.CreateTimer(
            static state =>
            {
                var (owner, caller) = ((CsatVoiceSurvey, ParkedCaller))state!;
                owner.OnWatchdog(caller);
            },
            (this, parked), _watchdogWindow, Timeout.InfiniteTimeSpan));
    }

    /// <summary>
    /// Takes a parked caller back for the <c>csat</c> arm, whose decision is not to survey it. True when the arm may act
    /// on the channel (it took the caller back, or the caller was never parked or is gone); false when a survey, a
    /// release or the watchdog already acts on it.
    /// </summary>
    internal bool Unpark(string channelName)
    {
        if (string.IsNullOrEmpty(channelName) || !_byName.TryGetValue(channelName, out var parked))
            return true;
        if (!parked.TryClaim())
            return false;
        Remove(parked);
        return true;
    }

    /// <summary>True when the caller with this channel name is parked here and its watchdog runs.</summary>
    internal bool IsWatchdogArmed(string channelName) =>
        _byName.TryGetValue(channelName, out var parked) && parked.WatchdogArmed;

    /// <summary>True while a caller with this channel name is parked or being surveyed on this pod.</summary>
    internal bool IsParked(string channelName) => _byName.ContainsKey(channelName);

    /// <inheritdoc />
    public async ValueTask<CsatVoiceSurveyOutcome> RunAsync(
        CsatVoiceSurveyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_byName.TryGetValue(request.CustomerChannel, out var parked) || !parked.TryClaim())
        {
            LogRefused(request.CustomerChannel, request.ConversationId);
            return new CsatVoiceSurveyOutcome { Status = CsatVoiceSurveyStatus.Refused };
        }

        parked.StopWatchdog();
        try
        {
            return await DriveAsync(parked, request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Remove(parked);
        }
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(CsatVoiceSurveyRelease release, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!_byName.TryGetValue(release.CustomerChannel, out var parked) || !parked.TryClaim())
        {
            // Never parked here, already released, surveyed, watched out or gone: nothing to do.
            return;
        }

        Remove(parked);
        LogReleased(parked.ChannelName, release.ConversationId, release.Reason);
        await HangupAsync(parked).ConfigureAwait(false);
    }

    /// <summary>
    /// Routes an ARI event of a parked channel: a DTMF digit, the prompt's <c>PlaybackFinished</c>, or the channel's
    /// end (<c>StasisEnd</c>, <c>ChannelHangupRequest</c>, <c>ChannelDestroyed</c>). Called on the ARI pump; never
    /// blocks and never throws.
    /// </summary>
    internal void OnAriEvent(AriEvent evt)
    {
        switch (evt)
        {
            case ChannelDtmfReceivedEvent { Channel.Id: { } id, Digit: { Length: 1 } digit }
                when _byChannelId.TryGetValue(id, out var parked):
                if (parked.Listening && digit[0] is >= '1' and <= '5')
                    parked.Digit.TrySetResult(digit[0] - '0');
                break;
            case PlaybackFinishedEvent { Playback: { } playback }:
                OnPlaybackFinished(playback);
                break;
            case StasisEndEvent { Channel.Id: { } id }:
                OnGone(id);
                break;
            case ChannelHangupRequestEvent { Channel.Id: { } id }:
                OnGone(id);
                break;
            case ChannelDestroyedEvent { Channel.Id: { } id }:
                OnGone(id);
                break;
        }
    }

    private void OnPlaybackFinished(AriPlayback playback)
    {
        const string ChannelTarget = "channel:";
        if (playback.TargetUri.StartsWith(ChannelTarget, StringComparison.Ordinal)
            && _byChannelId.TryGetValue(playback.TargetUri[ChannelTarget.Length..], out var parked)
            && string.Equals(parked.PlaybackId, playback.Id, StringComparison.Ordinal))
        {
            parked.PlaybackFinished.TrySetResult(playback.State);
        }
    }

    private void OnGone(string channelId)
    {
        if (!_byChannelId.TryGetValue(channelId, out var parked))
            return;
        parked.Gone.TrySetResult();
        // A caller still waiting for Pro is dropped here; a running survey reads Gone and ends itself.
        if (parked.TryClaim())
            Remove(parked);
    }

    private void OnWatchdog(ParkedCaller parked)
    {
        if (!parked.TryClaim())
            return;
        Remove(parked);
        _watchdogHangups.Add(1);
        LogWatchdog(parked.ChannelName, _watchdogWindow.TotalMilliseconds);
        _ = HangupAsync(parked);
    }

    private async Task<CsatVoiceSurveyOutcome> DriveAsync(
        ParkedCaller parked, CsatVoiceSurveyRequest request, CancellationToken ct)
    {
        if (parked.Gone.Task.IsCompleted)
            return Outcome(CsatVoiceSurveyStatus.CallerGone);

        var lang = LanguageOf(request.Locale);
        parked.PlaybackId = "csat-" + Guid.NewGuid().ToString("N");
        parked.Listening = true;
        try
        {
            await parked.Client.Channels.PlayAsync(
                parked.ChannelId, PromptMedia, lang, playbackId: parked.PlaybackId, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (parked.Gone.Task.IsCompleted)
                return Outcome(CsatVoiceSurveyStatus.CallerGone);
            LogPromptFailed(parked.ChannelName, request.ConversationId, ex.Message);
            await HangupAsync(parked).ConfigureAwait(false);
            return Outcome(CsatVoiceSurveyStatus.PromptFailed);
        }

        using var timers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // The prompt: a digit may barge in; a failed playback ends the survey at once (cell 0.6: decide on
            // PlaybackFinished.state, never on PlaybackStarted).
            var promptBound = Task.Delay(PromptBound, _time, timers.Token);
            await Task.WhenAny(parked.Digit.Task, parked.Gone.Task, parked.PlaybackFinished.Task, promptBound).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (await EndedAsync(parked, request) is { } early)
                return early;
            if (parked.PlaybackFinished.Task.IsCompleted
                && string.Equals(parked.PlaybackFinished.Task.Result, "failed", StringComparison.OrdinalIgnoreCase))
            {
                LogPromptFailed(parked.ChannelName, request.ConversationId, "PlaybackFinished state failed");
                await HangupAsync(parked).ConfigureAwait(false);
                return Outcome(CsatVoiceSurveyStatus.PromptFailed);
            }

            // The digit window, from the prompt's end.
            var window = Task.Delay(_digitWindow, _time, timers.Token);
            await Task.WhenAny(parked.Digit.Task, parked.Gone.Task, window).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (await EndedAsync(parked, request) is { } outcome)
                return outcome;

            await HangupAsync(parked).ConfigureAwait(false);
            return Outcome(CsatVoiceSurveyStatus.TimedOut);
        }
        finally
        {
            await timers.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A rating (the caller is then hung up) or the caller's own hangup; null while neither happened.</summary>
    private async Task<CsatVoiceSurveyOutcome?> EndedAsync(ParkedCaller parked, CsatVoiceSurveyRequest request)
    {
        if (parked.Digit.Task.IsCompleted)
        {
            var rating = parked.Digit.Task.Result;
            LogRated(parked.ChannelName, request.ConversationId, rating);
            await HangupAsync(parked).ConfigureAwait(false);
            return new CsatVoiceSurveyOutcome { Status = CsatVoiceSurveyStatus.Rated, Rating = rating };
        }

        if (parked.Gone.Task.IsCompleted)
            return Outcome(CsatVoiceSurveyStatus.CallerGone);
        return null;
    }

    private static CsatVoiceSurveyOutcome Outcome(CsatVoiceSurveyStatus status) => new() { Status = status };

    private async Task HangupAsync(ParkedCaller parked)
    {
        try
        {
            await parked.Client.Channels.HangupAsync(parked.ChannelId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogHangupFailed(parked.ChannelName, ex.Message);
        }
    }

    private void Remove(ParkedCaller parked)
    {
        parked.StopWatchdog();
        _byName.TryRemove(new KeyValuePair<string, ParkedCaller>(parked.ChannelName, parked));
        _byChannelId.TryRemove(new KeyValuePair<string, ParkedCaller>(parked.ChannelId, parked));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var parked in _byName.Values)
            parked.StopWatchdog();
        if (_ownsMeter)
            _meter.Dispose();
    }

    /// <summary>One caller parked in the survey step, and the waits its survey completes from ARI events.</summary>
    private sealed class ParkedCaller(IAriClient client, string channelId, string channelName)
    {
        private readonly Lock _watchdogLock = new();
        private int _claimed;
        private ITimer? _watchdog;
        private bool _watchdogStopped;

        public IAriClient Client { get; } = client;

        public string ChannelId { get; } = channelId;

        public string ChannelName { get; } = channelName;

        public volatile string? PlaybackId;

        public volatile bool Listening;

        public TaskCompletionSource<int> Digit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> PlaybackFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>True for the one path (survey, release, watchdog, the arm or the hangup) that acts on the caller.</summary>
        public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

        /// <summary>Starts the watchdog once, unless it was stopped or a path already claimed the caller.</summary>
        public void ArmWatchdog(Func<ITimer> create)
        {
            lock (_watchdogLock)
            {
                if (_watchdogStopped || _watchdog is not null || Volatile.Read(ref _claimed) != 0)
                    return;
                _watchdog = create();
            }
        }

        /// <summary>True while the watchdog runs (armed and not stopped).</summary>
        public bool WatchdogArmed
        {
            get
            {
                lock (_watchdogLock)
                    return _watchdog is not null;
            }
        }

        /// <summary>Stops the watchdog for good: a later <see cref="ArmWatchdog"/> does nothing.</summary>
        public void StopWatchdog()
        {
            lock (_watchdogLock)
            {
                _watchdogStopped = true;
                _watchdog?.Dispose();
                _watchdog = null;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[CSAT] Voice survey refused for channel {Channel} (conversation {ConversationId}): no caller with that channel is waiting on this pod.")]
    private partial void LogRefused(string channel, string conversationId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[CSAT] Channel {Channel} (conversation {ConversationId}) released by Pro ({Reason}); hanging up.")]
    private partial void LogReleased(string channel, string conversationId, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "[CSAT] Channel {Channel}: Pro neither ran nor released the survey within {WindowMs} ms; hanging up.")]
    private partial void LogWatchdog(string channel, double windowMs);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "[CSAT] Channel {Channel} (conversation {ConversationId}): the survey prompt failed: {Reason}; hanging up.")]
    private partial void LogPromptFailed(string channel, string conversationId, string reason);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[CSAT] Channel {Channel} (conversation {ConversationId}) rated {Rating}; hanging up.")]
    private partial void LogRated(string channel, string conversationId, int rating);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "[CSAT] Channel {Channel}: the survey hangup failed (the channel is gone): {Reason}")]
    private partial void LogHangupFailed(string channel, string reason);
}
