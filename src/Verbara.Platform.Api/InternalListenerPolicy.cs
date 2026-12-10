using Microsoft.AspNetCore.Hosting.Server;

namespace Verbara.Platform.Api;

/// <summary>
/// The listener addresses the Api's host is configured with, read from configuration the way the host reads them:
/// <c>urls</c> (<c>ASPNETCORE_URLS</c>, <c>--urls</c>), <c>http_ports</c> and <c>https_ports</c>
/// (<c>ASPNETCORE_HTTP_PORTS</c>, which the base image sets), the <c>Url</c> of every <c>Kestrel:Endpoints</c> entry,
/// and <c>preferHostingUrls</c>.
/// </summary>
internal sealed record ListenerSettings(
    string? Urls,
    string? HttpPorts,
    string? HttpsPorts,
    IReadOnlyList<string> EndpointUrls,
    bool PreferHostingUrls)
{
    /// <summary>No address set anywhere.</summary>
    public static ListenerSettings None { get; } = new(null, null, null, [], PreferHostingUrls: false);
}

/// <summary>
/// Service routes answer only on the Api's internal port (<c>Services:InternalPort</c>, default
/// <see cref="DefaultInternalPort"/>). In Production the Api refuses to start when that port is not a valid TCP port,
/// is not among the addresses the host binds, or is the only port it binds.
/// </summary>
/// <remarks>Phase A placeholder of service-routes-listen-inside: accepts everything until task 2.1 implements it.</remarks>
internal static class InternalListenerPolicy
{
    /// <summary>The internal port when <c>Services:InternalPort</c> is unset.</summary>
    public const int DefaultInternalPort = 5001;

    /// <summary>Reads the host's listener settings from <paramref name="configuration"/>.</summary>
    public static ListenerSettings ReadSettings(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return ListenerSettings.None;
    }

    /// <summary>
    /// Why the Api refuses to start with <paramref name="internalPort"/> (the raw <c>Services:InternalPort</c> value,
    /// <c>null</c> when unset) and <paramref name="settings"/>, or <c>null</c> when it accepts them.
    /// </summary>
    public static string? RefusalFor(string? internalPort, ListenerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _ = internalPort;
        return null;
    }

    /// <summary>
    /// Why the started Api must stop, judged on the addresses its server reports it bound, or <c>null</c> when they
    /// carry the internal port and another one.
    /// </summary>
    public static string? RefusalForBoundAddresses(string? internalPort, IReadOnlyCollection<string> boundAddresses)
    {
        ArgumentNullException.ThrowIfNull(boundAddresses);
        _ = internalPort;
        return null;
    }

    /// <summary>
    /// Once the server has started: stops the application, logging the refusal, when the addresses
    /// <paramref name="server"/> reports bound do not carry the internal port and another one.
    /// </summary>
    public static void StopUnlessBound(
        IServer server, string? internalPort, IHostApplicationLifetime lifetime, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(logger);
        _ = internalPort;
    }
}
