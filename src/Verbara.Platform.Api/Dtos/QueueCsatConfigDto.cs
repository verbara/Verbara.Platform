using System.Text.Json.Serialization;

namespace Verbara.Platform.Api.Dtos;

/// <summary>
/// Serialized projection of <c>Verbara.Platform.Queues.CsatConfig</c> (the per-queue CSAT solicitation config),
/// the optional <c>csat</c> member of the admin queue create and update bodies and of <c>QueueDto</c>
/// (csat-reaches-the-customer, design D-settings-api; wire shape frozen by <c>queue-csat-config.v2.json</c>). A queue
/// whose <see cref="Enabled"/> is <c>false</c> is never solicited for CSAT. <see cref="PreferredChannel"/> is always
/// written, as an explicit <c>null</c> when unset: both host serializers omit nulls, and the frozen wire object has
/// exactly three members. queue-csat-drops-template-choice removed <c>promptTemplateId</c>; a body that still sends it
/// reads as if it were absent (the host's JSON options skip unmapped members).
/// </summary>
/// <param name="Enabled">Whether CSAT is solicited for conversations from this queue.</param>
/// <param name="PreferredChannel">Preferred capture channel (<c>voice</c>/<c>webchat</c>/<c>email</c>/<c>sms</c>); null lets the engine pick.</param>
/// <param name="SamplingRatePercent">Percentage (0..100) of eligible conversations to solicit.</param>
internal sealed record QueueCsatConfigDto(
    bool Enabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PreferredChannel,
    int SamplingRatePercent);
