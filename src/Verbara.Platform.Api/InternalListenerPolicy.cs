using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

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
/// is not among the addresses the host binds, is bound on loopback only (where no caller reaches it), or is the only
/// port it binds.
/// </summary>
/// <remarks>
/// The addresses judged are the ones Kestrel binds after its own precedence, as verbara-lab PLT-SRI-07 measured it on
/// the runtime-deps 10.0 base image: any <c>Kestrel:Endpoints</c> entry replaces the hosting addresses unless
/// <c>preferHostingUrls</c> is true; the hosting addresses are <c>urls</c>, which overrides <c>http_ports</c> and
/// <c>https_ports</c>; with none of them, Kestrel's default <c>http://localhost:5000</c>. Once the server has
/// started, <see cref="StopUnlessBound"/> judges the addresses it reports bound, so a case the rule does not model
/// still stops the host. Program.cs calls <see cref="AddProductionChecks"/> from its production block, which reads
/// no configuration key itself, so scripts/check-env-example-startup-settings.py does not require
/// <c>Services__InternalPort</c> in the env examples: the image and appsettings.json give it a working default.
/// </remarks>
internal static partial class InternalListenerPolicy
{
    /// <summary>The internal port when <c>Services:InternalPort</c> is unset.</summary>
    public const int DefaultInternalPort = 5001;

    /// <summary>The configuration key of the internal port.</summary>
    public const string SettingKey = "Services:InternalPort";

    private const string KestrelDefaultAddress = "http://localhost:5000";

    /// <summary>Reads the host's listener settings from <paramref name="configuration"/>.</summary>
    public static ListenerSettings ReadSettings(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var endpointUrls = configuration.GetSection("Kestrel:Endpoints").GetChildren()
            .Select(endpoint => endpoint["Url"])
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Cast<string>()
            .ToArray();
        return new ListenerSettings(
            configuration["urls"],
            configuration["http_ports"],
            configuration["https_ports"],
            endpointUrls,
            string.Equals(configuration["preferHostingUrls"], "true", StringComparison.OrdinalIgnoreCase)
                || configuration["preferHostingUrls"] == "1");
    }

    /// <summary>
    /// The internal port <paramref name="value"/> names (<c>null</c> or empty: <see cref="DefaultInternalPort"/>), or
    /// <c>null</c> when it is not a TCP port from 1 to 65535.
    /// </summary>
    public static int? ParseInternalPort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DefaultInternalPort;
        return int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port is >= 1 and <= 65535
                ? port
                : null;
    }

    /// <summary>
    /// The addresses Kestrel binds with <paramref name="settings"/>, after its precedence between
    /// <c>Kestrel:Endpoints</c>, <c>urls</c> and <c>http_ports</c>/<c>https_ports</c>.
    /// </summary>
    public static IReadOnlyList<string> EffectiveAddresses(ListenerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var hosting = HostingAddresses(settings);
        if (settings.EndpointUrls.Count > 0 && !(settings.PreferHostingUrls && hosting.Count > 0))
            return settings.EndpointUrls;
        return hosting.Count > 0 ? hosting : [KestrelDefaultAddress];
    }

    /// <summary>
    /// Why the Api refuses to start with <paramref name="internalPort"/> (the raw <c>Services:InternalPort</c> value,
    /// <c>null</c> when unset) and <paramref name="settings"/>, or <c>null</c> when it accepts them.
    /// </summary>
    public static string? RefusalFor(string? internalPort, ListenerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Judge(internalPort, EffectiveAddresses(settings), "binds");
    }

    /// <summary>The refusal for the host configured by <paramref name="configuration"/>, or <c>null</c>.</summary>
    public static string? RefusalFor(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return RefusalFor(configuration[SettingKey], ReadSettings(configuration));
    }

    /// <summary>
    /// Why the started Api must stop, judged on the addresses its server reports it bound, or <c>null</c> when they
    /// carry the internal port and another one.
    /// </summary>
    public static string? RefusalForBoundAddresses(string? internalPort, IReadOnlyCollection<string> boundAddresses)
    {
        ArgumentNullException.ThrowIfNull(boundAddresses);
        return Judge(internalPort, boundAddresses, "bound");
    }

    /// <summary>
    /// Once the server has started: stops the application, logging the refusal, when the addresses
    /// <paramref name="server"/> reports bound do not carry the internal port and another one. A server that reports
    /// no address (an in-memory test server) is not judged; the pre-start rule stands for it.
    /// </summary>
    /// <remarks>
    /// The stop sets the process exit code to 1 (through <paramref name="setExitCode"/>, default
    /// <see cref="Environment.ExitCode"/>), so a restart policy or a CI step reads it as a failure, not a clean stop.
    /// </remarks>
    public static void StopUnlessBound(
        IServer server, string? internalPort, IHostApplicationLifetime lifetime, ILogger logger,
        Action<int>? setExitCode = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(logger);
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is null || addresses.Count == 0)
            return;
        if (RefusalForBoundAddresses(internalPort, addresses.ToArray()) is not { } refusal)
            return;
        LogStopping(logger, refusal);
        (setExitCode ?? (code => Environment.ExitCode = code))(1);
        lifetime.StopApplication();
    }

    /// <summary>
    /// The Production checks: adds the pre-start refusal to <paramref name="configErrors"/>, and once the server has
    /// started, stops the host when the addresses it bound do not carry the internal port and another one.
    /// </summary>
    public static void AddProductionChecks(WebApplication app, ICollection<string> configErrors)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(configErrors);
        if (RefusalFor(app.Configuration) is { } refusal)
            configErrors.Add(refusal);
        var internalPort = app.Configuration[SettingKey];
        app.Lifetime.ApplicationStarted.Register(() => StopUnlessBound(
            app.Services.GetRequiredService<IServer>(), internalPort, app.Lifetime, app.Logger));
    }

    private static string? Judge(string? internalPortValue, IReadOnlyCollection<string> addresses, string verb)
    {
        var listed = string.Join(";", addresses);
        if (ParseInternalPort(internalPortValue) is not { } internalPort)
        {
            return $"{SettingKey} is '{internalPortValue}', which is not a TCP port from 1 to 65535; set it to the " +
                $"port service routes answer on (default {DefaultInternalPort}), which the Api must also listen on";
        }

        var ports = addresses.Select(PortOf).ToHashSet();
        var reachable = addresses.Any(address => PortOf(address) == internalPort && !IsLoopback(address));
        if (reachable && ports.Any(port => port != internalPort))
            return null;

        var why = !ports.Contains(internalPort)
            ? "no address listens on it, so every service route would answer 421"
            : !reachable
                ? "it listens there on loopback only, so no caller outside the Api's own container reaches it"
                : "it is the only port, so nothing serves the public routes";
        return $"{SettingKey} is {internalPort}, but the Api {verb} {listed}: {why}. Service routes answer only on " +
            $"the internal port, so the Api listens on it and on a public port: set ASPNETCORE_URLS to both, for " +
            $"example http://+:5000;http://+:{internalPort}";
    }

    /// <summary>
    /// The port of a listener address (<c>http://+:5000</c>, <c>http://[::]:5001</c>, <c>http://localhost</c>);
    /// without one, the scheme's default. -1 when the address carries no readable port.
    /// </summary>
    private static int PortOf(string address)
    {
        var text = address.Trim();
        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        var https = schemeEnd > 0 && text[..schemeEnd].Equals("https", StringComparison.OrdinalIgnoreCase);
        var authority = schemeEnd >= 0 ? text[(schemeEnd + 3)..] : text;
        var pathAt = authority.IndexOf('/', StringComparison.Ordinal);
        if (pathAt >= 0)
            authority = authority[..pathAt];
        var hostEnd = authority.StartsWith('[') ? authority.IndexOf(']', StringComparison.Ordinal) : 0;
        var colon = authority.IndexOf(':', Math.Max(hostEnd, 0));
        if (colon < 0)
            return https ? 443 : 80;
        return int.TryParse(authority[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            ? port
            : -1;
    }

    /// <summary>
    /// Whether a listener address binds only the loopback interface: <c>localhost</c>, <c>127.x.y.z</c> or
    /// <c>[::1]</c>. A wildcard (<c>+</c>, <c>*</c>, <c>0.0.0.0</c>, <c>[::]</c>) or any other host is not.
    /// </summary>
    private static bool IsLoopback(string address)
    {
        var text = address.Trim();
        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        var authority = schemeEnd >= 0 ? text[(schemeEnd + 3)..] : text;
        var pathAt = authority.IndexOf('/', StringComparison.Ordinal);
        if (pathAt >= 0)
            authority = authority[..pathAt];
        string host;
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']', StringComparison.Ordinal);
            host = close > 0 ? authority[1..close] : authority;
        }
        else
        {
            var colon = authority.IndexOf(':', StringComparison.Ordinal);
            host = colon >= 0 ? authority[..colon] : authority;
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    private static List<string> HostingAddresses(ListenerSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Urls))
            return Split(settings.Urls).ToList();
        return Split(settings.HttpPorts).Select(port => $"http://[::]:{port}")
            .Concat(Split(settings.HttpsPorts).Select(port => $"https://[::]:{port}"))
            .ToList();
    }

    private static string[] Split(string? value) =>
        (value ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Stopping the Api: {Refusal}")]
    private static partial void LogStopping(ILogger logger, string refusal);
}
