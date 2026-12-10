using System.Text.Json.Serialization;
using Verbara.Platform.Queues;

namespace Verbara.Platform.Api.Endpoints;

/// <summary>
/// supervisors-read-the-agent-roster (design D2) — one agent of <c>GET /api/v1/roster/agents</c>: the monitoring fields
/// only. <see cref="State"/> is written PascalCase, as <see cref="TransferTargetAgentDto"/> writes it. The three nullable
/// members are always written, as an explicit null when unset (<c>JsonIgnoreCondition.Never</c>), because both of the
/// host's serializers omit nulls and the contract promises seven members.
/// </summary>
internal sealed record AgentRosterItemDto(
    string Id,
    string DisplayName,
    AgentState State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? StateChangedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? TeamId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? TeamName,
    bool CanAcceptWork);
