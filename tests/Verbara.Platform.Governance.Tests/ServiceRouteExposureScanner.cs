using System.Text.RegularExpressions;

namespace Verbara.Platform.Governance.Tests;

/// <summary>
/// Pure, I/O-free check that an nginx configuration does not forward the Api's service routes
/// (<c>/api/&lt;version&gt;/internal/...</c> and <c>/api/&lt;version&gt;/csat/responses/{email,sms}</c>, with or
/// without the version segment, in any letter case) to an upstream. Other Verbara services call these routes
/// with the shared service key on the internal network; a shipped front door answers 404 for them.
/// </summary>
/// <remarks>
/// Three rules, each checked in every <c>server</c> block:
/// <list type="number">
/// <item>The first regex location is the deny location: it returns 404, proxies nothing, and its pattern
/// matches every generated service-route path. No regex location precedes it, so none can win for a service
/// route whatever its pattern, and no exact or <c>^~</c> location that proxies names a service route or a
/// prefix of one (those stop nginx before it tests regexes).</item>
/// <item>No location is nested inside another (nginx tests the regexes nested in the selected prefix location
/// before the server-level ones).</item>
/// <item>The server refuses any request whose raw path carries a <c>.</c> or <c>..</c> segment, literal or
/// percent-encoded, with an <c>if ($request_uri ~* ...) { return 404; }</c> outside any location. nginx merges
/// slashes before it resolves <c>..</c> and the Api does not, so such a path can look like a public route to
/// nginx and a service route to the Api.</item>
/// </list>
/// </remarks>
internal static partial class ServiceRouteExposureScanner
{
    /// <summary>The service-route families, written after <c>/api/&lt;version&gt;/</c>; <c>{id}</c> is a fresh segment.</summary>
    private static readonly string[] Families =
    [
        "internal/agent-tenant/{id}",
        "internal/user-access/{id}/{id}",
        "internal/hub-audit",
        "csat/responses/email",
        "csat/responses/sms",
    ];

    /// <summary>The version classes the Api routes, or a gateway could be asked for (empty = the unversioned alias).</summary>
    private static readonly string[] Versions = ["v1/", "V1/", "v1.0/", "v2/", ""];

    /// <summary>The version classes the dot-segment probes use: versioned and the unversioned alias.</summary>
    private static readonly string[] DotProbeVersions = ["v1/", ""];

    /// <summary>Paths with no dot segment that the dot-segment refusal must leave alone.</summary>
    internal static readonly string[] RefusalNegatives =
    [
        "/.well-known/",
        "/.well-known/acme-challenge/token",
        "/api/v1/admin/queues",
        "/api/v1/admin/queues?next=../x",
        "/hubs/platform",
        "/ws/webchat/session",
        "/health",
        "/assets/app.1.js",
        "/api/v1/csat/responses/email.",
    ];

    /// <summary>
    /// Every service-route path, as nginx sees it after it normalizes the request (percent-decoded, slashes
    /// merged), in each letter-case, version and suffix class: the forms that reach a service endpoint behind
    /// the unguarded gateway and the forms the deny pattern also covers.
    /// </summary>
    public static IReadOnlyList<string> ProtectedPaths(string id)
    {
        var raw = new List<string>();
        foreach (var family in Families)
        {
            var rest = family.Replace("{id}", id, StringComparison.Ordinal);
            foreach (var version in Versions)
            {
                var remainder = version + rest;
                foreach (var path in CaseForms(remainder))
                {
                    raw.Add(path);
                    raw.Add(path + "/");
                    if (family.StartsWith("internal/", StringComparison.Ordinal))
                        raw.Add(path + ".");
                }

                raw.Add("/api//" + remainder);
                raw.Add("/api/" + version + "/" + rest);
                raw.Add("/api/" + version + "%" + ((int)rest[0]).ToString("x2", System.Globalization.CultureInfo.InvariantCulture) + rest[1..]);
            }
        }

        return raw.Select(Normalize).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>The raw request lines with a dot segment that the server-level refusal must answer.</summary>
    public static IReadOnlyList<string> DotSegmentProbes(string id)
    {
        var probes = new List<string>();
        string[] dotDot = ["..", "%2e%2e", "%2E.", ".%2e", "%2E%2E"];
        foreach (var rest in Families.Select(f => f.Replace("{id}", id, StringComparison.Ordinal)))
        {
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            var head = rest[..slash];
            var tail = rest[(slash + 1)..];
            foreach (var prefix in DotProbeVersions.Select(version => "/api/" + version + head))
            {
                foreach (var dots in dotDot)
                {
                    probes.Add($"{prefix}//{dots}/{tail}");
                    probes.Add($"{prefix}/x/{dots}/{tail}");
                }

                probes.Add($"{prefix}/./{tail}");
                probes.Add($"{prefix}/%2e/{tail}");
                probes.Add($"{prefix}%2f..%2f{tail}");
                probes.Add($"{prefix}%2F%2e%2E%2F{tail}");
                probes.Add($"{prefix}/{tail}/..?probe=1");
                probes.Add($"{prefix}/{tail}/.");
                probes.Add($"{prefix}/{tail}/..");
            }
        }

        return probes;
    }

    /// <summary>nginx's normalization for location matching, without dot segments: percent-decoding and merged slashes.</summary>
    public static string Normalize(string raw)
    {
        var path = raw.Split('?')[0];
        return MergedSlashes().Replace(Uri.UnescapeDataString(path), "/");
    }

    /// <summary>
    /// The condition pattern of an <c>if ($var op "pattern")</c> directive, as nginx reads it: the last word with
    /// exactly one closing parenthesis removed. The tokenizer leaves that parenthesis on the quoted pattern.
    /// </summary>
    public static string IfPattern(NginxDirective ifDirective)
    {
        var last = ifDirective.Args[^1];
        if (!last.EndsWith(')'))
            throw new FormatException($"Line {ifDirective.Line}: the 'if' condition does not end with ')'.");
        return last[..^1];
    }

    /// <summary>The location nginx selects for <paramref name="path"/> among a server block's directives.</summary>
    public static NginxDirective? SelectLocation(IReadOnlyList<NginxDirective> serverChildren, string path)
    {
        var locations = serverChildren.Where(d => d.Name == "location" && d.Children is not null).ToList();

        foreach (var location in locations)
        {
            if (Modifier(location) == "=" && LocationPath(location) == path)
                return location;
        }

        NginxDirective? longest = null;
        foreach (var location in locations)
        {
            var modifier = Modifier(location);
            if (modifier is not ("" or "^~"))
                continue;
            var prefix = LocationPath(location);
            if (path.StartsWith(prefix, StringComparison.Ordinal)
                && (longest is null || prefix.Length > LocationPath(longest).Length))
            {
                longest = location;
            }
        }

        if (longest is not null && Modifier(longest) == "^~")
            return longest;

        foreach (var location in locations)
        {
            if (Modifier(location) is "~" or "~*" && LocationRegex(location).IsMatch(path))
                return location;
        }

        return longest;
    }

    /// <summary>Every way <paramref name="config"/> lets a service route reach an upstream; empty when none.</summary>
    public static IReadOnlyList<string> Check(string config)
    {
        var id = "fresh-" + Guid.NewGuid().ToString("N")[..12];
        var protectedPaths = ProtectedPaths(id);
        var violations = new List<string>();
        var directives = NginxAccessLogScanner.Parse(config);

        foreach (var nested in NginxAccessLogScanner.Descendants(directives)
            .Where(d => d.Name == "location" && d.Children is not null)
            .SelectMany(d => d.Children!.Where(c => c.Name == "location").Select(c => (Parent: d, Child: c))))
        {
            violations.Add(
                $"location '{string.Join(' ', nested.Child.Args)}' (line {nested.Child.Line}) is nested inside location " +
                $"'{string.Join(' ', nested.Parent.Args)}' (line {nested.Parent.Line}); nginx tests nested regexes before " +
                "the server's deny location, so no location may be nested.");
        }

        var servers = NginxAccessLogScanner.Descendants(directives).Where(d => d.Name == "server" && d.Children is not null).ToList();
        if (servers.Count == 0)
            violations.Add("the configuration has no server block; the check reached nothing.");

        foreach (var server in servers)
        {
            CheckDenyLocation(server, protectedPaths, violations);
            CheckPrefixLocations(server, protectedPaths, violations);
            CheckDotSegmentRefusal(server, id, violations);
        }

        return violations;
    }

    private static void CheckDenyLocation(NginxDirective server, IReadOnlyList<string> protectedPaths, List<string> violations)
    {
        var regexLocations = server.Children!
            .Where(d => d.Name == "location" && d.Children is not null && Modifier(d) is "~" or "~*")
            .ToList();
        if (regexLocations.Count == 0)
        {
            violations.Add(
                $"server block (line {server.Line}) has no deny location for the service routes; " +
                $"for example '{protectedPaths[0]}' is forwarded to {Upstream(SelectLocation(server.Children!, protectedPaths[0]))}.");
            return;
        }

        var deny = regexLocations[0];
        var denyName = $"location '{string.Join(' ', deny.Args)}' (line {deny.Line})";
        if (Proxies(deny) || !Returns404(deny))
        {
            violations.Add(
                $"server block (line {server.Line}): its first regex location, {denyName}, is not the deny location " +
                "(return 404, no proxy_pass); no regex location may precede the deny location, because it could win " +
                $"for a service route. It forwards, for example, '{protectedPaths.FirstOrDefault(p => LocationRegex(deny).IsMatch(p)) ?? "(none of the generated paths)"}'.");
        }

        foreach (var path in protectedPaths)
        {
            var selected = SelectLocation(server.Children!, path);
            if (selected is null || Proxies(selected) || !Returns404(selected))
            {
                violations.Add(
                    $"server block (line {server.Line}): the service-route path '{path}' selects " +
                    $"{(selected is null ? "no location" : $"location '{string.Join(' ', selected.Args)}' (line {selected.Line})")}, " +
                    $"which {(selected is not null && Proxies(selected) ? $"forwards it to {Upstream(selected)}" : "does not answer 404")}.");
            }
        }
    }

    private static void CheckPrefixLocations(NginxDirective server, IReadOnlyList<string> protectedPaths, List<string> violations)
    {
        foreach (var location in server.Children!.Where(d => d.Name == "location" && d.Children is not null && Proxies(d)))
        {
            var modifier = Modifier(location);
            if (modifier is not ("=" or "^~"))
                continue;
            var path = LocationPath(location);
            var namesARoute = ServiceRouteFamily().IsMatch(path)
                || protectedPaths.Any(p => p.StartsWith(path, StringComparison.OrdinalIgnoreCase));
            if (namesARoute)
            {
                violations.Add(
                    $"server block (line {server.Line}): location '{modifier} {path}' (line {location.Line}) forwards a " +
                    "service route or a prefix of one, and nginx tests no regex location after an exact or '^~' match.");
            }
        }
    }

    private static void CheckDotSegmentRefusal(NginxDirective server, string id, List<string> violations)
    {
        var refusals = server.Children!
            .Where(d => d.Name == "if" && d.Children is not null
                && d.Args.Count >= 3 && d.Args[0] == "($request_uri" && d.Args[1] == "~*"
                && d.Children.Any(c => c.Name == "return" && c.Args is ["404", ..]))
            .ToList();
        if (refusals.Count == 0)
        {
            violations.Add(
                $"server block (line {server.Line}) has no server-level 'if ($request_uri ~* ...) {{ return 404; }}' " +
                "refusing dot segments; nginx merges slashes before it resolves '..' and the Api does not, so " +
                $"'/api/v1/internal//../hub-audit' is a public path to nginx and a service route to the Api.");
            return;
        }

        var refusal = refusals[0];
        Regex pattern;
        try
        {
            pattern = new Regex(IfPattern(refusal), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            violations.Add($"server block (line {server.Line}): the dot-segment refusal (line {refusal.Line}) does not compile: {ex.Message}");
            return;
        }

        foreach (var probe in DotSegmentProbes(id).Where(p => !pattern.IsMatch(p)))
        {
            violations.Add(
                $"server block (line {server.Line}): the dot-segment refusal (line {refusal.Line}) lets '{probe}' through.");
        }

        foreach (var negative in RefusalNegatives.Where(n => pattern.IsMatch(n)))
        {
            violations.Add(
                $"server block (line {server.Line}): the dot-segment refusal (line {refusal.Line}) refuses '{negative}', " +
                "which carries no dot segment.");
        }
    }

    public static bool Proxies(NginxDirective location) =>
        NginxAccessLogScanner.Descendants(location.Children ?? []).Any(d => d.Name == "proxy_pass");

    private static bool Returns404(NginxDirective location) =>
        location.Children?.Any(d => d.Name == "return" && d.Args is ["404", ..]) == true;

    private static string Upstream(NginxDirective? location) =>
        location is null
            ? "nothing"
            : NginxAccessLogScanner.Descendants(location.Children ?? []).FirstOrDefault(d => d.Name == "proxy_pass") is { Args.Count: > 0 } proxyPass
                ? proxyPass.Args[0]
                : "no upstream";

    private static string Modifier(NginxDirective location) => location.Args switch
    {
        [var m, _] when m is "=" or "^~" or "~" or "~*" => m,
        _ => "",
    };

    private static string LocationPath(NginxDirective location) => location.Args[^1];

    private static Regex LocationRegex(NginxDirective location) =>
        new(LocationPath(location),
            (Modifier(location) == "~*" ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

    private static IEnumerable<string> CaseForms(string remainder)
    {
        yield return "/api/" + remainder;
        yield return "/API/" + remainder.ToUpperInvariant();
        yield return "/Api/" + MixedCase(remainder);
        yield return "/api/" + remainder.ToUpperInvariant();
        yield return "/api/" + MixedCase(remainder);
    }

    /// <summary>Upper-cases the first letter of every segment and of every word after a hyphen.</summary>
    private static string MixedCase(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (i == 0 || chars[i - 1] is '/' or '-')
                chars[i] = char.ToUpperInvariant(chars[i]);
        }

        return new string(chars);
    }

    [GeneratedRegex("/{2,}")]
    private static partial Regex MergedSlashes();

    [GeneratedRegex("^/api/(v[^/]*/)?(internal|csat/responses/(email|sms))(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceRouteFamily();
}
