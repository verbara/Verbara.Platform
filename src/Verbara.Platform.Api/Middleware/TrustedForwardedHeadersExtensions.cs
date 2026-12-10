using Microsoft.AspNetCore.HttpOverrides;

namespace Verbara.Platform.Api.Middleware;

/// <summary>
/// Trust <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> from the upstream proxies configured in
/// <c>ForwardedHeaders:TrustedProxies</c> (CIDR networks). Default empty: no header trust, so
/// <c>RemoteIpAddress</c> is the raw socket peer (no behaviour change for single-node deploys). See spec §4.5.
/// Moved unchanged out of Program.cs (api-startup-refusal-exits-cleanly, to keep its LOC budget).
/// </summary>
internal static class TrustedForwardedHeadersExtensions
{
    public static WebApplication UseTrustedForwardedHeaders(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var trustedProxies = app.Configuration.GetSection("ForwardedHeaders:TrustedProxies").GetChildren()
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrEmpty(v))
            .Cast<string>()
            .ToArray();
        if (trustedProxies.Length > 0)
        {
            var fwdOptions = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            };
            fwdOptions.KnownIPNetworks.Clear();
            fwdOptions.KnownProxies.Clear();
            foreach (var cidr in trustedProxies)
            {
                fwdOptions.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(cidr));
            }
            app.UseForwardedHeaders(fwdOptions);
        }

        return app;
    }
}
