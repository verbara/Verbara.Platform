using System.Text.Json.Serialization;

namespace Verbara.Platform.Api.Dtos;

/// <summary>
/// Serialized projection of <c>Verbara.Platform.Queues.CsatConfig</c> (the per-queue CSAT solicitation config),
/// the optional <c>csat</c> member of the admin queue create and update bodies and of <c>QueueDto</c>
/// (csat-reaches-the-customer, design D-settings-api; wire shape frozen by <c>queue-csat-config.v1.json</c>). A queue
/// whose <see cref="Enabled"/> is <c>false</c> is never solicited for CSAT. <see cref="PreferredChannel"/> and
/// <see cref="PromptTemplateId"/> are always written, as an explicit <c>null</c> when unset: both host serializers omit
/// nulls, and the frozen wire object has exactly four members.
/// </summary>
/// <param name="Enabled">Whether CSAT is solicited for conversations from this queue.</param>
/// <param name="PreferredChannel">Preferred capture channel (<c>voice</c>/<c>webchat</c>/<c>email</c>/<c>sms</c>); null lets the engine pick.</param>
/// <param name="PromptTemplateId">A <c>csat_templates</c> id of the caller's tenant; stored and returned; not read at dispatch in this release.</param>
/// <param name="SamplingRatePercent">Percentage (0..100) of eligible conversations to solicit.</param>
internal sealed record QueueCsatConfigDto(
    bool Enabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PreferredChannel,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PromptTemplateId,
    int SamplingRatePercent);
