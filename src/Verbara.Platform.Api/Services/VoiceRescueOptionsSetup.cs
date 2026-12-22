using System.Globalization;
using Microsoft.Extensions.Options;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// Binds <see cref="VoiceRescueOptions"/> from the <c>VoiceRescue</c> section the way
/// <see cref="LastAgentRoutingOptionsSetup"/> binds its own: explicit <c>TryParse</c>, no reflection binder, so it stays
/// AOT-safe (rescue-callback-follows-the-dial-outcome task 1.4). Durations are <see cref="TimeSpan"/> text in the
/// invariant culture (<c>00:01:00</c>); <c>RetryDelays</c> is an array (<c>VoiceRescue:RetryDelays:0</c>,
/// <c>VoiceRescue:RetryDelays:1</c>, or <c>VoiceRescue__RetryDelays__0</c> in the environment) that replaces the whole
/// default when any element is set. An unparsable or out-of-range value fails startup with a message naming the key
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

    /// <summary>
    /// Copies every key the section sets onto <paramref name="options"/>. An unparsable value leaves the default in
    /// place here and is reported by <see cref="FindUnparsable"/>, which the validator runs at startup.
    /// </summary>
    public static void Bind(IConfiguration section, VoiceRescueOptions options)
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(options);

        var delays = SetRetryDelayElements(section);
        if (delays.Count > 0)
        {
            // One unparsable element keeps the whole default; FindUnparsable reports it.
            var parsed = new List<TimeSpan>(delays.Count);
            foreach (var (_, value) in delays)
            {
                if (TryParseDuration(value, out var delay))
                    parsed.Add(delay);
            }

            if (parsed.Count == delays.Count)
                options.RetryDelays = parsed;
        }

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
        var scalar = section["RetryDelays"];
        if (!string.IsNullOrWhiteSpace(scalar))
            failures.Add($"{RetryDelaysKey} must be an array ({RetryDelaysKey}:0, {RetryDelaysKey}:1), not a single " +
                $"value (got '{scalar}').");
        foreach (var (index, value) in SetRetryDelayElements(section))
            AddIfNotDuration(failures, $"{RetryDelaysKey}:{index}", value);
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
    /// The <c>RetryDelays</c> elements that carry a value, in index order (the configuration orders numeric keys
    /// numerically). Empty elements count as unset.
    /// </summary>
    private static List<(string Index, string Value)> SetRetryDelayElements(IConfiguration section)
    {
        var elements = new List<(string, string)>();
        foreach (var child in section.GetSection("RetryDelays").GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value))
                elements.Add((child.Key, child.Value));
        }

        return elements;
    }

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
/// settle 1 to 30 s; the outcome margin 1 s to 5 min; the rescue window 1 min to 2 h), plus every value of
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

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void AddIfOutOfRange(List<string> failures, string key, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min || value > max)
            failures.Add($"{key} must be between {Format(min)} and {Format(max)} (got {Format(value)}).");
    }

    private static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);
}
