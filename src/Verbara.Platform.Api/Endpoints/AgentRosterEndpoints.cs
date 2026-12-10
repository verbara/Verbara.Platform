using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Platform.Core;
using Verbara.Platform.Queues;
using Verbara.Platform.Queues.Services;

namespace Verbara.Platform.Api.Endpoints;

/// <summary>
/// supervisors-read-the-agent-roster: <c>GET /api/v1/roster/agents</c>, every agent of the caller's tenant with the
/// monitoring fields only (design D2), for whoever holds <c>contacts:conversation:monitor</c> (design D1,
/// Platform/ADR-0047 addendum 2026-12-10).
/// </summary>
/// <remarks>
/// The gate is the permission alone, with no role gate: a manager whose role claim is <c>Agent</c> holds it through
/// its tenant role, and <c>SupervisorPlus</c> would shut it out. It is mapped from
/// <see cref="ConversationEndpoints.MapConversationEndpoints"/>, beside the transfer-target pickers, because gate #9 of
/// <c>scripts/check-endpoint-invariants.py</c> freezes the size of <c>Program.cs</c>.
/// </remarks>
internal static class AgentRosterEndpoints
{
    /// <summary>The page size the team names are read with.</summary>
    internal const int TeamPageSize = 200;

    public static void MapAgentRosterEndpoints(this IEndpointRouteBuilder app)
    {
        var roster = app.MapGroup("/roster")
            .RequireAuthorization("Permission:contacts:conversation:monitor")
            .RequireOperationalTenant();

        // The permission refusal is a bare 403, and the operational gate's refusal a 409 TenantTypeMismatchProblem;
        // neither is written by the handler, so both are declared here.
        roster.MapGet("/agents", ListRosterAgents)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces<TenantTypeMismatchProblem>(StatusCodes.Status409Conflict);
    }

    private static async Task<Ok<PagedResult<AgentRosterItemDto>>> ListRosterAgents(
        HttpContext context,
        [FromServices] IAgentStore agents,
        [FromServices] ITeamStore teams,
        [FromServices] IAgentAccountStatusLookup accountStatus,
        string? search,
        int page = 1,
        int pageSize = 100,
        CancellationToken ct = default)
    {
        var tenantId = GetTenantId(context);

        // Every agent of the tenant: the caller's own, Offline ones and those whose user is not Active included
        // (spec "...every agent of the caller's tenant and no other"). Every store call takes the resolved tenant.
        var listed = (await agents.ListAllAsync(tenantId, ct))
            .Where(agent => NameListPaging.MatchesSearch(agent.DisplayName, search))
            .ToList();

        // design D4: canAcceptWork is the routing rule, a routable state and an Active user, with one account-status
        // lookup for the whole set (the transfer-target pattern).
        var active = await accountStatus.GetActiveUserIdsAsync(
            tenantId, listed.Select(agent => agent.UserId).Distinct().ToList(), ct);

        // design D5: the tenant's team names, read once; a team id with no team of the tenant has no name.
        var teamNames = await ReadTeamNamesAsync(teams, tenantId, ct);

        var items = listed
            .OrderBy(agent => agent.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(agent => agent.AgentId.Value, StringComparer.Ordinal)
            .Select(agent => ToItem(agent, teamNames, active))
            .ToList();

        return TypedResults.Ok(NameListPaging.Page(items, page, pageSize));
    }

    /// <summary>The roster item of <paramref name="agent"/>; a team id with no team of the tenant has no name.</summary>
    private static AgentRosterItemDto ToItem(
        Agent agent, Dictionary<EntityId, string> teamNames, IReadOnlySet<EntityId> active)
    {
        string? teamId = null;
        string? teamName = null;
        if (agent.TeamId is { } team)
        {
            teamId = team.Value;
            teamName = teamNames.GetValueOrDefault(team);
        }

        return new AgentRosterItemDto(
            agent.AgentId.Value,
            agent.DisplayName,
            agent.State,
            agent.StateChangedAt,
            teamId,
            teamName,
            AgentStateMachine.IsRoutable(agent.State) && active.Contains(agent.UserId));
    }

    /// <summary>Every team of <paramref name="tenantId"/>, by id, walked to the last page.</summary>
    private static async Task<Dictionary<EntityId, string>> ReadTeamNamesAsync(
        ITeamStore teams, TenantId tenantId, CancellationToken ct)
    {
        var names = new Dictionary<EntityId, string>();
        for (var page = 1; ; page++)
        {
            var result = await teams.ListAsync(tenantId, new PagedQuery(page, TeamPageSize), ct);
            foreach (var team in result.Items)
                names[team.TeamId] = team.Name;
            if (result.Items.Count < TeamPageSize || !result.HasNextPage)
                return names;
        }
    }

    private static TenantId GetTenantId(HttpContext context)
    {
        if (context.Items.TryGetValue("TenantId", out var val) && val is TenantId tid)
            return tid;

        throw new InvalidOperationException("Tenant ID not resolved");
    }
}
