namespace Verbara.Platform.Api.Services;

/// <summary>
/// Host options of the outcome-driven voice callback rescue (section <c>VoiceRescue</c>, rescue-callback-follows-the-dial-outcome
/// design D2, D3, D5, D8, D11; Platform/ADR-0054). Bound without the reflection binder and validated at startup by
/// <see cref="VoiceRescueOptionsSetup"/>; the defaults are the design's, and <see cref="HangupCauseWait"/> keeps 2 s
/// because phase 0 measured the response-to-<c>Hangup</c> gap at 0.264 ms at most (task 0.5).
/// </summary>
public sealed class VoiceRescueOptions
{
    /// <summary>The delay before call 2 and the delay before call 3 (D5): exactly two, each 30 s to 30 min.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } = DefaultRetryDelays;

    /// <summary>
    /// Added to the AMI action-response timeout and the ring timeout to give an attempt's deadline (D2). 1 s to 5 min.
    /// </summary>
    public TimeSpan OutcomeMargin { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long past a call's due time local failures (no connection, open circuit, unhealthy trunk) are retried
    /// before the rescue escalates <c>voice_unavailable</c> (D8). 1 min to 2 h.
    /// </summary>
    public TimeSpan RescueWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a <c>Reason 0</c>/<c>1</c>/<c>3</c> failure waits for the dialed leg's <c>Hangup</c> cause (D3). 1 s to 10 s.
    /// </summary>
    public TimeSpan HangupCauseWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The delay before the rescue-row removal is repeated once, against the bridge's whole-row saves (D11). 1 s to 30 s.
    /// </summary>
    public TimeSpan RowSettle { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The delays between the re-deliveries of an observed dial outcome whose write on the original did not return
    /// (rescue-callback-follow-ups design D4): one to three, each 0.5 s to 30 s. Their number is the number of
    /// re-deliveries; from the attempt's deadline until its stale bound each sweep applies the outcome too, even if some are left.
    /// </summary>
    public IReadOnlyList<TimeSpan> OutcomeApplyRetryDelays { get; set; } = DefaultOutcomeApplyRetryDelays;

    /// <summary>The design's spacing: 1 min before call 2, 5 min before call 3.</summary>
    public static IReadOnlyList<TimeSpan> DefaultRetryDelays { get; } = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    /// <summary>The design's re-delivery delays: 1 s, 3 s and 10 s.</summary>
    public static IReadOnlyList<TimeSpan> DefaultOutcomeApplyRetryDelays { get; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10)];

    public const int RetryDelayCount = 2;
    public static readonly TimeSpan MinRetryDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MinOutcomeMargin = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxOutcomeMargin = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinRescueWindow = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxRescueWindow = TimeSpan.FromHours(2);
    public static readonly TimeSpan MinHangupCauseWait = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxHangupCauseWait = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MinRowSettle = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxRowSettle = TimeSpan.FromSeconds(30);
    public const int MinOutcomeApplyRetryDelayCount = 1;
    public const int MaxOutcomeApplyRetryDelayCount = 3;
    public static readonly TimeSpan MinOutcomeApplyRetryDelay = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan MaxOutcomeApplyRetryDelay = TimeSpan.FromSeconds(30);
}
