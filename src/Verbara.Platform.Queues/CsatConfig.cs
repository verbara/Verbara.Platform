using Verbara.Platform.Core;

namespace Verbara.Platform.Queues;

/// <summary>
/// Per-queue customer-satisfaction (CSAT) solicitation configuration
/// (csat-runner Phase A). A queue whose <see cref="Enabled"/> is <c>false</c>
/// (the default) is never solicited for CSAT. Persisted in the
/// <c>queue_configs</c> columns <c>csat_enabled</c>, <c>csat_channel</c> and
/// <c>csat_sampling_rate</c>. There is no per-queue template choice
/// (queue-csat-drops-template-choice, owner ruling 2026-12-09): the prompt is
/// resolved by tenant, channel and locale.
/// </summary>
/// <param name="Enabled">Whether CSAT is solicited for conversations from this queue.</param>
/// <param name="PreferredChannel">
/// Preferred capture channel (<c>voice</c>, <c>webchat</c>, <c>email</c>, or
/// <c>sms</c>); null lets the engine pick by conversation channel.
/// </param>
/// <param name="SamplingRatePercent">
/// Percentage (0..100) of eligible conversations to solicit; enforced by a
/// <c>0..100</c> CHECK constraint on <c>csat_sampling_rate</c>.
/// </param>
public sealed record CsatConfig(
    bool Enabled,
    string? PreferredChannel,
    int SamplingRatePercent);
