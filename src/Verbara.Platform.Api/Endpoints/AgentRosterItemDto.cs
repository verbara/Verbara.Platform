using Verbara.Platform.Queues;

namespace Verbara.Platform.Api.Endpoints;

/// <summary>
/// supervisors-read-the-agent-roster (design D2) — one agent of <c>GET /api/v1/roster/agents</c>: the monitoring fields
/// only. <see cref="State"/> is written PascalCase, as <see cref="TransferTargetAgentDto"/> writes it.
/// </summary>
internal sealed record AgentRosterItemDto(
    string Id,
    string DisplayName,
    AgentState State,
    DateTimeOffset? StateChangedAt,
    string? TeamId,
    string? TeamName,
    bool CanAcceptWork);
