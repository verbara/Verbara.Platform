using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Verbara.Platform.Api.Tests.ServiceRoutes;

/// <summary>
/// Test-only access to the Api's internal port (service-routes-listen-inside, design D12). TestServer reports
/// <c>Connection.LocalPort</c> 0 for every request (measured in verbara-lab LPK-0), so a service route called through
/// <c>WebApplicationFactory</c> would never look like it arrived on the internal port. Two forms set it:
/// <list type="bullet">
///   <item><see cref="SendAsync"/> sends one request through <see cref="TestServer.SendAsync"/> with
///   <c>Connection.LocalPort</c> (and, when given, <c>RemoteIpAddress</c>) set on the context, no reflection;</item>
///   <item><see cref="AddLocalPortMarker"/> registers a startup filter that, ahead of the Api's own pipeline, sets
///   <c>Connection.LocalPort</c> from the <see cref="MarkerHeader"/> request header and removes it, so a fixture's
///   <see cref="HttpClient"/> can send on the internal port with <see cref="OnInternalPort"/> or
///   <see cref="MarkerHandler"/>.</item>
/// </list>
/// Nothing here exists in <c>src/</c>; a governance test fails if production code assigns <c>Connection.LocalPort</c>.
/// </summary>
internal static class InternalPortRequests
{
    /// <summary>The Api's internal port by default (<c>Services:InternalPort</c>).</summary>
    public const int InternalPort = 5001;

    /// <summary>The Api's public port in the image and every shipped stack.</summary>
    public const int PublicPort = 5000;

    /// <summary>The request header the startup filter of <see cref="AddLocalPortMarker"/> reads.</summary>
    public const string MarkerHeader = "X-Test-Connection-Local-Port";

    /// <summary>Registers the startup filter that sets <c>Connection.LocalPort</c> from <see cref="MarkerHeader"/>.</summary>
    public static IServiceCollection AddLocalPortMarker(this IServiceCollection services)
    {
        if (!services.Any(d => d.ServiceType == typeof(IStartupFilter) && d.ImplementationType == typeof(LocalPortMarkerStartupFilter)))
            services.AddSingleton<IStartupFilter, LocalPortMarkerStartupFilter>();
        return services;
    }

    /// <summary>Marks every request <paramref name="client"/> sends as arriving on <paramref name="port"/>.</summary>
    public static HttpClient OnInternalPort(this HttpClient client, int port = InternalPort)
    {
        client.DefaultRequestHeaders.Remove(MarkerHeader);
        client.DefaultRequestHeaders.Add(MarkerHeader, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return client;
    }

    /// <summary>A handler that marks each request it passes on as arriving on <paramref name="port"/>.</summary>
    public static DelegatingHandler MarkerHandler(int port = InternalPort) => new MarkingHandler(port);

    /// <summary>
    /// Sends one request through <paramref name="server"/> with <c>Connection.LocalPort</c> set to
    /// <paramref name="localPort"/>, and <c>Connection.RemoteIpAddress</c> to <paramref name="remoteIp"/> when given.
    /// </summary>
    public static async Task<PortResponse> SendAsync(
        TestServer server,
        int localPort,
        HttpMethod method,
        string pathAndQuery,
        IReadOnlyDictionary<string, string>? headers = null,
        string? jsonBody = null,
        IPAddress? remoteIp = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        var queryAt = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        var path = queryAt < 0 ? pathAndQuery : pathAndQuery[..queryAt];
        var query = queryAt < 0 ? string.Empty : pathAndQuery[queryAt..];

        var context = await server.SendAsync(ctx =>
        {
            ctx.Connection.LocalPort = localPort;
            if (remoteIp is not null)
                ctx.Connection.RemoteIpAddress = remoteIp;
            ctx.Request.Method = method.Method;
            ctx.Request.Path = new PathString(path);
            ctx.Request.QueryString = new QueryString(query);
            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                if (string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase))
                    ctx.Request.Host = HostString.FromUriComponent(value);
                else
                    ctx.Request.Headers[name] = value;
            }

            if (jsonBody is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(jsonBody);
                ctx.Request.ContentType = "application/json";
                ctx.Request.ContentLength = bytes.Length;
                ctx.Request.Body = new MemoryStream(bytes);
                // TestServer's own body features read its request pipe, not a replaced Body; point both at this one.
                ctx.Features.Set<IRequestBodyPipeFeature>(new RequestBodyPipeFeature(ctx));
                ctx.Features.Set<IHttpRequestBodyDetectionFeature>(HasBody.Instance);
            }
        });

        string body;
        using (var reader = new StreamReader(context.Response.Body, Encoding.UTF8))
            body = await reader.ReadToEndAsync();
        return new PortResponse((HttpStatusCode)context.Response.StatusCode, body);
    }

    /// <summary>The status and body a request sent by <see cref="SendAsync"/> got.</summary>
    internal sealed record PortResponse(HttpStatusCode StatusCode, string Body);

    private sealed class LocalPortMarkerStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(MarkerHeader, out var value)
                    && int.TryParse(value.ToString(), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var port))
                {
                    context.Connection.LocalPort = port;
                    context.Request.Headers.Remove(MarkerHeader);
                }

                await nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public static readonly HasBody Instance = new();

        public bool CanHaveBody => true;
    }

    private sealed class MarkingHandler(int port) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove(MarkerHeader);
            request.Headers.Add(MarkerHeader, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return base.SendAsync(request, cancellationToken);
        }
    }
}
