using System.Text.Json;
using Verbara.Platform.Api.Serialization;

namespace Verbara.Platform.Api.Middleware;

/// <summary>
/// Marks a service route: an endpoint that Realtime or the mail service calls with <c>X-Service-Key</c>, served only
/// on a connection that arrived on the Api's internal port (<c>Services:InternalPort</c>).
/// </summary>
internal sealed class ServiceRouteMetadata
{
    public static readonly ServiceRouteMetadata Instance = new();

    private ServiceRouteMetadata()
    {
    }
}

internal static class ServiceRouteEndpointExtensions
{
    /// <summary>
    /// Serves every endpoint of <paramref name="group"/> only on the internal port; on any other port
    /// <see cref="ServiceRouteFenceMiddleware"/> answers 421.
    /// </summary>
    public static RouteGroupBuilder RequireInternalPort(this RouteGroupBuilder group)
    {
        group.WithMetadata(ServiceRouteMetadata.Instance);
        return group;
    }
}

/// <summary>
/// Service routes answer only on the Api's internal port. Runs after routing, so it reads the endpoint the router
/// selected (every case, version and alias form of a service route carries <see cref="ServiceRouteMetadata"/>), and
/// before tenant resolution, authentication and the licence gate. The port is the connection's local port, the port
/// of the listener the request arrived on, never the Host header or a forwarding header. A service route on any other
/// port gets 421 Misdirected Request and no handler runs. Every other endpoint passes on every port.
/// </summary>
internal sealed class ServiceRouteFenceMiddleware
{
    private readonly RequestDelegate _next;
    private readonly int _internalPort;

    public ServiceRouteFenceMiddleware(RequestDelegate next, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _next = next;
        // An unusable value matches no port, so every service route answers 421 (Production refuses to start first).
        _internalPort = InternalListenerPolicy.ParseInternalPort(configuration[InternalListenerPolicy.SettingKey]) ?? -1;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (context.Connection.LocalPort == _internalPort
            || context.GetEndpoint()?.Metadata.GetMetadata<ServiceRouteMetadata>() is null)
        {
            return _next(context);
        }

        return WriteMisdirectedAsync(context, _internalPort);
    }

    private static Task WriteMisdirectedAsync(HttpContext context, int internalPort)
    {
        context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
        context.Response.ContentType = "application/problem+json";
        var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
        {
            Status = StatusCodes.Status421MisdirectedRequest,
            Title = "Service routes answer only on the Api's internal port",
            Detail = internalPort > 0
                ? $"Send this request to the Api's internal port ({internalPort}), for example http://platform-api:{internalPort}."
                : $"{InternalListenerPolicy.SettingKey} is not a valid TCP port, so no port serves this route.",
            Instance = context.Request.Path.Value,
        };
        return context.Response.WriteAsync(
            JsonSerializer.Serialize(problem, ApiJsonContext.Default.ProblemDetails),
            context.RequestAborted);
    }
}
