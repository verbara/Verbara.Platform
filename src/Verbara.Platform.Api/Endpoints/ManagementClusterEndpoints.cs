using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Platform.Api.Middleware;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Pro.Cluster;
using Verbara.Sdk.Pro.Cluster.Drain;
using Verbara.Sdk.Pro.Cluster.Registry;
using Verbara.Sdk.Pro.Cluster.Transport;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Verbara.Platform.Api.Endpoints;

internal static class ManagementClusterEndpoints
{
    private const string ClusterNotRegistered = "Cluster not registered";

    // The server pool keeps this id for its health data and refuses it, compared Ordinal, so another casing is a valid
    // id. The Sdk exposes no constant for it.
    private const string ReservedNodeId = "status-refused";

    public static void MapManagementClusterEndpoints(this IEndpointRouteBuilder app)
    {
        // No RequireLicenseFeature here: /management/* endpoints are the platform
        // administration surface, gated by PlatformAdminOnly. The license gate protects
        // tenant-facing features (dialer, analytics, agent-assist), not the admin console
        // of the installation itself — blocking platform admins from managing their own
        // cluster when no license is loaded is an operational hole, not a safeguard.
        var group = app.MapGroup("/management/cluster")
            .RequireAuthorization("PlatformAdminOnly");

        group.MapGet("/status", GetStatus);
        group.MapGet("/nodes", ListNodes);
        group.MapGet("/nodes/{nodeId}", GetNode);
        group.MapPost("/nodes/{nodeId}/drain", DrainNode);
        group.MapPost("/nodes", CreateNode);
        group.MapPut("/nodes/{nodeId}", UpdateNode);
        group.MapDelete("/nodes/{nodeId}", DeleteNode);
        group.MapDelete("/nodes/{nodeId}/drain", CancelDrain);
        group.MapPost("/nodes/{nodeId}/force-drain", ForceDrain);
        group.MapGet("/instances", ListInstances);
    }

    private static Ok<MgmtClusterStatusDto> GetStatus(IServiceProvider services)
    {
        var manager = services.GetService<ClusterManager>();
        if (manager is null)
            return TypedResults.Ok(new MgmtClusterStatusDto("local", [], 0, 0, [], []));

        var status = manager.GetStatus();
        return TypedResults.Ok(new MgmtClusterStatusDto(
            status.InstanceId,
            status.Nodes.Select(MapNodeToDto).ToList(),
            status.TotalChannels,
            status.TotalAgents,
            status.ActiveDrains.Select(MapDrainToDto).ToList(),
            status.LiveInstances.Select(MapInstanceToDto).ToList()));
    }

    private static async Task<IResult> ListNodes(IServiceProvider services, CancellationToken ct)
    {
        var transport = services.GetService<ClusterTransportBase>();
        if (transport is null)
            return Results.Ok(Array.Empty<MgmtClusterNodeDto>());

        var nodes = await transport.GetNodesAsync(ct);
        return Results.Ok(nodes.Select(MapNodeToDto).ToList());
    }

    private static async Task<Results<Ok<MgmtClusterNodeDto>, NotFound>> GetNode(string nodeId, IServiceProvider services, CancellationToken ct)
    {
        var transport = services.GetService<ClusterTransportBase>();
        if (transport is null)
            return TypedResults.NotFound();

        var nodes = await transport.GetNodesAsync(ct);
        var node = nodes.FirstOrDefault(n => n.NodeId == nodeId);
        return node is null ? TypedResults.NotFound() : TypedResults.Ok(MapNodeToDto(node));
    }

    private static async Task<IResult> DrainNode(
        string nodeId,
        [FromBody] MgmtDrainNodeRequest body,
        IServiceProvider services,
        CancellationToken ct)
    {
        var manager = services.GetService<ClusterManager>();
        if (manager is null)
            return Results.Problem(ClusterNotRegistered, statusCode: 503);

        var options = new DrainOptions
        {
            Timeout = body.GracePeriodSeconds.HasValue
                ? TimeSpan.FromSeconds(body.GracePeriodSeconds.Value)
                : TimeSpan.FromMinutes(10),
        };

        var status = await manager.Drain.StartDrainAsync(nodeId, options, ct);
        return Results.Accepted($"/management/cluster/nodes/{nodeId}", MapDrainToDto(status));
    }

    private static async Task<IResult> CreateNode(
        [FromBody] CreateNodeRequest body,
        [FromServices] IServiceProvider services,
        CancellationToken ct)
    {
        // Ahead of the manager: it registers the node and opens its AMI connection before the pool would refuse the id.
        if (string.IsNullOrWhiteSpace(body.NodeId))
            return Results.BadRequest(new ErrorResponse("Node id must not be blank"));
        if (string.Equals(body.NodeId, ReservedNodeId, StringComparison.Ordinal))
            return Results.BadRequest(new ErrorResponse($"Node id '{ReservedNodeId}' is reserved"));

        var manager = services.GetService<ClusterManager>();
        if (manager is null)
            return Results.Problem(ClusterNotRegistered, statusCode: 503);

        var existing = manager.GetStatus().Nodes.FirstOrDefault(n => n.NodeId == body.NodeId);
        if (existing is not null)
            return Results.Conflict(new ErrorResponse($"Node '{body.NodeId}' already exists"));

        var nodeOptions = new ClusterNodeOptions
        {
            Ami = new AmiConnectionOptions
            {
                Hostname = body.AmiHostname,
                Port = body.AmiPort,
                Username = body.AmiUsername,
                Password = body.AmiPassword,
            },
            Weight = body.Weight,
            PriorityTier = body.PriorityTier,
            MaxCapacity = body.MaxCapacity,
            Tags = body.Tags,
        };

        var added = await manager.AddNodeAsync(body.NodeId, nodeOptions, ct);

        // A node this replica does not serve (usually one a live peer owns) stays a warm standby here, absent from the
        // status view: the add still did its work, so 202 answers with the node the manager returned (#530).
        var status = manager.GetStatus();
        var node = status.Nodes.FirstOrDefault(n => n.NodeId == body.NodeId);
        return node is not null
            ? Results.Created($"/management/cluster/nodes/{body.NodeId}", MapNodeToDto(node))
            : Results.Accepted($"/management/cluster/nodes/{body.NodeId}", MapNodeToDto(added));
    }

    private static async Task<IResult> UpdateNode(
        string nodeId,
        [FromBody] UpdateNodeRequest body,
        [FromServices] IServiceProvider services,
        CancellationToken ct)
    {
        var manager = services.GetService<ClusterManager>();
        if (manager is null)
            return Results.Problem(ClusterNotRegistered, statusCode: 503);

        var tags = body.Tags is not null
            ? (IReadOnlyDictionary<string, string>)body.Tags
            : null;

        var existing = manager.GetStatus().Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        if (existing is null)
        {
            // Pro's UpdateNodeAsync writes nothing for a node its registry lacks, so an unserved row is written directly.
            var transport = services.GetService<ClusterTransportBase>();
            var row = transport is null ? null : await FindUnservedRowAsync(transport, manager, nodeId, ct);
            if (row is null)
                return Results.NotFound(new ErrorResponse($"Node '{nodeId}' not found"));

            await transport!.UpdateNodeAsync(nodeId, new NodeUpdate(body.Weight, body.PriorityTier, body.MaxCapacity, tags), ct);

            var stored = (await transport.GetNodesAsync(ct)).FirstOrDefault(n => n.NodeId == nodeId);
            return stored is not null
                ? Results.Ok(MapNodeToDto(stored))
                : Results.NotFound(new ErrorResponse($"Node '{nodeId}' not found"));
        }

        await manager.UpdateNodeAsync(nodeId, body.Weight, body.PriorityTier, body.MaxCapacity, tags, ct);

        var updated = manager.GetStatus().Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        return updated is not null
            ? Results.Ok(MapNodeToDto(updated))
            : Results.Ok(new ErrorResponse("Node updated but not found in status"));
    }

    private static async Task<IResult> DeleteNode(
        string nodeId,
        [FromServices] IServiceProvider services,
        CancellationToken ct)
    {
        var manager = services.GetService<ClusterManager>();
        if (manager is null)
            return Results.Problem(ClusterNotRegistered, statusCode: 503);

        var existing = manager.GetStatus().Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        if (existing is null)
        {
            var transport = services.GetService<ClusterTransportBase>();
            var row = transport is null ? null : await FindUnservedRowAsync(transport, manager, nodeId, ct);
            if (row is null)
                return Results.NotFound(new ErrorResponse($"Node '{nodeId}' not found"));

            // Removing a Draining row would leave its stored drain state, which a re-added node of the same id inherits.
            if (row.State is NodeState.Draining)
                return Results.BadRequest(new ErrorResponse($"Cannot delete node in '{row.State}' state. Drain and wait for completion first."));

            await manager.RemoveNodeAsync(nodeId, ct);
            return Results.NoContent();
        }

        if (existing.State is NodeState.Healthy or NodeState.Draining)
            return Results.BadRequest(new ErrorResponse($"Cannot delete node in '{existing.State}' state. Drain and wait for completion first."));

        await manager.RemoveNodeAsync(nodeId, ct);
        return Results.NoContent();
    }

    private static async Task<Results<Ok<StatusUpdateResponse>, ProblemHttpResult, NotFound<ErrorResponse>>> CancelDrain(
        string nodeId,
        [FromServices] IServiceProvider services,
        CancellationToken ct)
    {
        var manager = services.GetService<ClusterManager>();
        if (manager is null)
            return TypedResults.Problem(ClusterNotRegistered, statusCode: 503);

        var drainStatus = manager.Drain.GetDrainStatus(nodeId);
        if (drainStatus is null)
            return TypedResults.NotFound(new ErrorResponse($"No active drain for node '{nodeId}'"));

        await manager.Drain.CancelDrainAsync(nodeId, ct);
        return TypedResults.Ok(new StatusUpdateResponse(nodeId, "drain_cancelled"));
    }

    private static async Task<Results<Ok<StatusUpdateResponse>, ProblemHttpResult, NotFound<ErrorResponse>>> ForceDrain(
        string nodeId,
        [FromServices] IServiceProvider services,
        CancellationToken ct)
    {
        var manager = services.GetService<ClusterManager>();
        if (manager is null)
            return TypedResults.Problem(ClusterNotRegistered, statusCode: 503);

        var drainStatus = manager.Drain.GetDrainStatus(nodeId);
        if (drainStatus is null)
            return TypedResults.NotFound(new ErrorResponse($"No active drain for node '{nodeId}'"));

        await manager.Drain.ForceDrainAsync(nodeId, ct);
        return TypedResults.Ok(new StatusUpdateResponse(nodeId, "force_drained"));
    }

    private static IResult ListInstances([FromServices] IServiceProvider services)
    {
        var manager = services.GetService<ClusterManager>();
        if (manager is null)
            return Results.Ok(Array.Empty<MgmtInstanceDto>());

        var status = manager.GetStatus();
        return Results.Ok(status.LiveInstances.Select(MapInstanceToDto).ToList());
    }

    /// <summary>
    /// The stored row of a node this replica's status view lacks, when no live instance serves it (#530): a
    /// <see cref="NodeState.Draining"/> or <see cref="NodeState.Offline"/> row, the two states Pro's reconciliation pass
    /// never caches, whose owner is absent or not live. Like that pass, it judges ownership only from a live
    /// set that holds this replica; otherwise, and for every other row, <c>null</c>.
    /// </summary>
    private static async Task<ClusterNode?> FindUnservedRowAsync(
        ClusterTransportBase transport, ClusterManager manager, string nodeId, CancellationToken ct)
    {
        var row = (await transport.GetNodesAsync(ct)).FirstOrDefault(n => n.NodeId == nodeId);
        if (row is not { State: NodeState.Draining or NodeState.Offline })
            return null;

        var live = await transport.GetLiveInstancesAsync(ct);
        bool IsLive(string? id) => id is not null && live.Any(i => string.Equals(i.InstanceId, id, StringComparison.Ordinal));

        return IsLive(manager.GetStatus().InstanceId) && !IsLive(row.OwnerInstanceId) ? row : null;
    }

    private static MgmtClusterNodeDto MapNodeToDto(ClusterNode n) =>
        new(n.NodeId, n.State.ToString().ToLowerInvariant(), n.Weight,
            n.PriorityTier, n.MaxCapacity, n.AsteriskVersion,
            n.StartupTime?.ToString("O"));

    private static MgmtDrainStatusDto MapDrainToDto(DrainStatus d) =>
        new(d.NodeId, d.State.ToString().ToLowerInvariant(),
            d.StartedAt, d.Deadline, d.InitialCallCount,
            d.RemainingCallCount, d.NaturallyCompleted, d.ForceDisconnected,
            d.EstimatedTimeToZero);

    private static MgmtInstanceDto MapInstanceToDto(InstanceInfo i) =>
        new(i.InstanceId, i.LastSeen, i.OwnedNodeIds, i.TotalChannels, i.TotalAgents);
}

// ─── DTOs ─────────────────────────────────────────────────────────────────────

internal sealed record MgmtClusterStatusDto(
    string InstanceId,
    IReadOnlyList<MgmtClusterNodeDto> Nodes,
    int TotalChannels,
    int TotalAgents,
    IReadOnlyList<MgmtDrainStatusDto> ActiveDrains,
    IReadOnlyList<MgmtInstanceDto> Instances);

internal sealed record MgmtClusterNodeDto(
    string NodeId,
    string State,
    double Weight,
    int PriorityTier,
    int MaxCapacity,
    string? AsteriskVersion,
    string? StartupTime);

internal sealed record MgmtDrainNodeRequest(int? GracePeriodSeconds);

internal sealed record MgmtDrainStatusDto(
    string NodeId,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset Deadline,
    int InitialCallCount,
    int RemainingCallCount,
    int NaturallyCompleted,
    int ForceDisconnected,
    TimeSpan? EstimatedTimeToZero);

internal sealed record CreateNodeRequest(
    string NodeId, string AmiHostname, int AmiPort,
    string AmiUsername, string AmiPassword,
    double Weight = 1.0, int PriorityTier = 0,
    int MaxCapacity = 500,
    Dictionary<string, string>? Tags = null);

internal sealed record UpdateNodeRequest(
    double? Weight, int? PriorityTier,
    int? MaxCapacity, Dictionary<string, string>? Tags);

internal sealed record MgmtInstanceDto(
    string InstanceId, DateTimeOffset LastSeen,
    IReadOnlyList<string> OwnedNodeIds,
    int TotalChannels, int TotalAgents);
