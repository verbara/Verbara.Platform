using System.Globalization;
using Microsoft.Extensions.Options;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Binds <see cref="VoiceRescueOptions"/> from the <c>VoiceRescue</c> section the way
/// <see cref="LastAgentRoutingOptionsSetup"/> binds its own: explicit <c>TryParse</c>, no reflection binder, so it stays
/// AOT-safe (rescue-callback-follows-the-dial-outcome task 1.4). Durations are <see cref="TimeSpan"/> text in the
/// invariant culture (<c>00:01:00</c>); <c>RetryDelays</c> is an array (<c>VoiceRescue:RetryDelays:0</c>,
/// <c>VoiceRescue:RetryDelays:1</c>, or <c>VoiceRescue__RetryDelays__0</c> in the environment) that replaces the whole
/// default when any element is set, and so is <c>OutcomeApplyRetryDelays</c>. An unparsable or out-of-range value fails startup with a message naming the key
/// (<see cref="VoiceRescueOptionsValidator"/> + <c>ValidateOnStart</c>); an empty value counts as unset and keeps the
/// default.
/// </summary>
internal static class VoiceRescueOptionsSetup
{
    public const string SectionName = "VoiceRescue";

    public const string RetryDelaysKey = SectionName + ":RetryDelays";
    public const string OutcomeMarginKey = SectionName + ":OutcomeMargin";
    public const string RescueWindowKey = SectionName + ":RescueWindow";
    public const string HangupCauseWaitKey = SectionName + ":HangupCauseWait";
    public const string RowSettleKey = SectionName + ":RowSettle";
    public const string OutcomeApplyRetryDelaysKey = SectionName + ":OutcomeApplyRetryDelays";

    /// <summary>
    /// Copies every key the section sets onto <paramref name="options"/>. An unparsable value leaves the default in
    /// place here and is reported by <see cref="FindUnparsable"/>, which the validator runs at startup.
    /// </summary>
    public static void Bind(IConfiguration section, VoiceRescueOptions options)
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(options);

        if (TryReadDurations(section, "RetryDelays", out var retryDelays))
            options.RetryDelays = retryDelays;
        if (TryReadDurations(section, "OutcomeApplyRetryDelays", out var applyDelays))
            options.OutcomeApplyRetryDelays = applyDelays;

        if (TryParseDuration(section["OutcomeMargin"], out var margin))
            options.OutcomeMargin = margin;
        if (TryParseDuration(section["RescueWindow"], out var window))
            options.RescueWindow = window;
        if (TryParseDuration(section["HangupCauseWait"], out var wait))
            options.HangupCauseWait = wait;
        if (TryParseDuration(section["RowSettle"], out var settle))
            options.RowSettle = settle;
    }

    /// <summary>One failure per key the section sets to a value <see cref="Bind"/> cannot read.</summary>
    public static IReadOnlyList<string> FindUnparsable(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);

        var failures = new List<string>();
        AddUnparsableElements(failures, section, "RetryDelays", RetryDelaysKey);
        AddUnparsableElements(failures, section, "OutcomeApplyRetryDelays", OutcomeApplyRetryDelaysKey);
        AddIfNotDuration(failures, OutcomeMarginKey, section["OutcomeMargin"]);
        AddIfNotDuration(failures, RescueWindowKey, section["RescueWindow"]);
        AddIfNotDuration(failures, HangupCauseWaitKey, section["HangupCauseWait"]);
        AddIfNotDuration(failures, RowSettleKey, section["RowSettle"]);
        return failures;
    }

    /// <summary>Registers the binding and the validation run at startup.</summary>
    public static IServiceCollection AddVoiceRescueOptionsBinding(this IServiceCollection services)
    {
        services.AddOptions<VoiceRescueOptions>()
            .Configure<IConfiguration>((options, configuration) => Bind(configuration.GetSection(SectionName), options))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<VoiceRescueOptions>>(provider =>
            new VoiceRescueOptionsValidator(provider.GetRequiredService<IConfiguration>().GetSection(SectionName)));
        return services;
    }

    /// <summary>
    /// Reads the array <paramref name="name"/>. False when no element is set, or when one is unparsable: that keeps the
    /// whole default, and <see cref="FindUnparsable"/> reports it.
    /// </summary>
    private static bool TryReadDurations(IConfiguration section, string name, out List<TimeSpan> durations)
    {
        var elements = SetElements(section, name);
        durations = new List<TimeSpan>(elements.Count);
        foreach (var (_, value) in elements)
        {
            if (!TryParseDuration(value, out var duration))
                return false;
            durations.Add(duration);
        }

        return durations.Count > 0;
    }

    private static void AddUnparsableElements(List<string> failures, IConfiguration section, string name, string key)
    {
        var scalar = section[name];
        if (!string.IsNullOrWhiteSpace(scalar))
            failures.Add($"{key} must be an array ({key}:0, {key}:1), not a single value (got '{scalar}').");
        foreach (var (index, value) in SetElements(section, name))
            AddIfNotDuration(failures, $"{key}:{index}", value);
    }

    /// <summary>
    /// The elements of the array <paramref name="name"/> that carry a value, in index order (the configuration orders
    /// numeric keys numerically). Empty elements count as unset.
    /// </summary>
    private static List<(string Index, string Value)> SetElements(IConfiguration section, string name) =>
        section.GetSection(name).GetChildren()
            .Where(child => !string.IsNullOrWhiteSpace(child.Value))
            .Select(child => (child.Key, child.Value!))
            .ToList();

    private static void AddIfNotDuration(List<string> failures, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !TryParseDuration(value, out _))
            failures.Add($"{key} must be a duration such as 00:00:30 (got '{value}').");
    }

    private static bool TryParseDuration(string? value, out TimeSpan result) =>
        TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out result);
}

/// <summary>
/// The ranges of task 1.4 (each retry delay 30 s to 30 min, exactly two; the hangup-cause wait 1 to 10 s; the row
/// settle 1 to 30 s; the outcome margin 1 s to 5 min; the rescue window 1 min to 2 h) and of rescue-callback-follow-ups
/// task 1.3 (one to three outcome re-delivery delays, each 0.5 s to 30 s), plus every value of
/// <paramref name="section"/> the binder could not read; each failure names its key.
/// </summary>
internal sealed class VoiceRescueOptionsValidator(IConfiguration section) : IValidateOptions<VoiceRescueOptions>
{
    public ValidateOptionsResult Validate(string? name, VoiceRescueOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>(VoiceRescueOptionsSetup.FindUnparsable(section));
        var delays = options.RetryDelays;
        if (delays is null || delays.Count != VoiceRescueOptions.RetryDelayCount)
        {
            failures.Add($"{VoiceRescueOptionsSetup.RetryDelaysKey} must hold exactly {VoiceRescueOptions.RetryDelayCount} " +
                $"delays, the one before call 2 and the one before call 3 (got {delays?.Count ?? 0}).");
        }
        else
        {
            for (var i = 0; i < delays.Count; i++)
                AddIfOutOfRange(failures, $"{VoiceRescueOptionsSetup.RetryDelaysKey}:{i}", delays[i],
                    VoiceRescueOptions.MinRetryDelay, VoiceRescueOptions.MaxRetryDelay);
        }

        AddIfOutOfRange(failures, VoiceRescueOptionsSetup.OutcomeMarginKey, options.OutcomeMargin,
            VoiceRescueOptions.MinOutcomeMargin, VoiceRescueOptions.MaxOutcomeMargin);
        AddIfOutOfRange(failures, VoiceRescueOptionsSetup.RescueWindowKey, options.RescueWindow,
            VoiceRescueOptions.MinRescueWindow, VoiceRescueOptions.MaxRescueWindow);
        AddIfOutOfRange(failures, VoiceRescueOptionsSetup.HangupCauseWaitKey, options.HangupCauseWait,
            VoiceRescueOptions.MinHangupCauseWait, VoiceRescueOptions.MaxHangupCauseWait);
        AddIfOutOfRange(failures, VoiceRescueOptionsSetup.RowSettleKey, options.RowSettle,
            VoiceRescueOptions.MinRowSettle, VoiceRescueOptions.MaxRowSettle);

        var applyDelays = options.OutcomeApplyRetryDelays;
        if (applyDelays is null
            || applyDelays.Count is < VoiceRescueOptions.MinOutcomeApplyRetryDelayCount or > VoiceRescueOptions.MaxOutcomeApplyRetryDelayCount)
        {
            failures.Add($"{VoiceRescueOptionsSetup.OutcomeApplyRetryDelaysKey} must hold " +
                $"{VoiceRescueOptions.MinOutcomeApplyRetryDelayCount} to {VoiceRescueOptions.MaxOutcomeApplyRetryDelayCount} " +
                $"delays (got {applyDelays?.Count ?? 0}).");
        }
        else
        {
            for (var i = 0; i < applyDelays.Count; i++)
                AddIfOutOfRange(failures, $"{VoiceRescueOptionsSetup.OutcomeApplyRetryDelaysKey}:{i}", applyDelays[i],
                    VoiceRescueOptions.MinOutcomeApplyRetryDelay, VoiceRescueOptions.MaxOutcomeApplyRetryDelay);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void AddIfOutOfRange(List<string> failures, string key, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min || value > max)
            failures.Add($"{key} must be between {Format(min)} and {Format(max)} (got {Format(value)}).");
    }

    private static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);
}
