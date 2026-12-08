namespace Verbara.Platform.Governance.Tests;

/// <summary>
/// Tree scan of the shipped nginx configurations (the same set <see cref="NginxGatewayAccessLogTests"/> discovers):
/// none forwards the Api's service routes, in any letter case, version form or suffix, and every server block
/// refuses dot segments before it chooses a location. Every other path keeps the location it had before the
/// deny location was added. Includes unit tests of the nginx location selector and liveness self-tests: each
/// way a configuration could forward a service route must turn the check red.
/// </summary>
public sealed class ServiceRouteExposureTests
{
    private const string Refusal = """  if ($request_uri ~* "^[^?]*(/|%2f)(\.|%2e){1,2}(/|%2f|\?|$)") { return 404; }""";

    private const string Deny = "  location ~* ^/api/(v[^/]*/)?(internal|csat/responses/(email|sms))(/|$) { return 404; }";

    private const string GoodConfig =
        "server {\n" +
        "  listen 80;\n" +
        Refusal + "\n" +
        Deny + "\n" +
        "  location /hubs/ { proxy_pass http://realtime; }\n" +
        "  location /api/ { proxy_pass http://api; }\n" +
        "  location /ws/ { proxy_pass http://api; }\n" +
        "  location /health { proxy_pass http://api; }\n" +
        "  location / { proxy_pass http://web; }\n" +
        "}\n";

    /// <summary>
    /// The location each path that is not a service route selected before the deny location existed, by
    /// configuration. A configuration missing from this table fails, so a new shipped one is classified here.
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, string>> UnchangedRouting = new(StringComparer.Ordinal)
    {
        ["docker/nginx-gateway.conf"] = new(StringComparer.Ordinal)
        {
            ["/health"] = "/health",
            ["/api/v1/admin/queues"] = "/api/",
            ["/hubs/platform"] = "/hubs/",
            ["/ws/webchat/session"] = "/ws/",
            ["/api/v1/csat/responses/email."] = "/api/",
            ["/api/v1/csat/responses/sms."] = "/api/",
            ["/.well-known/acme-challenge/token"] = "/",
            ["/assets/app.1.js"] = "/",
            ["/"] = "/",
        },
        ["docker/nginx-loadbalancer.conf"] = new(StringComparer.Ordinal)
        {
            ["/health"] = "/",
            ["/api/v1/admin/queues"] = "/",
            ["/hubs/platform"] = "/",
            ["/ws/webchat/session"] = "/",
            ["/api/v1/csat/responses/email."] = "/",
            ["/api/v1/csat/responses/sms."] = "/",
            ["/.well-known/acme-challenge/token"] = "/",
            ["/assets/app.1.js"] = "/",
            ["/"] = "/",
        },
    };

    [Theory]
    [MemberData(nameof(NginxGatewayAccessLogTests.ShippedConfs), MemberType = typeof(NginxGatewayAccessLogTests))]
    public void ShippedConf_ShouldForwardNoServiceRoute(string conf)
    {
        var violations = ServiceRouteExposureScanner.Check(ReadRepoFile(conf));

        string.Join(Environment.NewLine, violations.Take(12)).Should().BeEmpty(
            $"{conf} is a shipped front door; the service routes are called with the shared service key by other " +
            "Verbara services on the internal network, never through it");
    }

    [Theory]
    [MemberData(nameof(NginxGatewayAccessLogTests.ShippedConfs), MemberType = typeof(NginxGatewayAccessLogTests))]
    public void ShippedConf_ShouldKeepTheRoutingOfEveryOtherPath(string conf)
    {
        UnchangedRouting.Should().ContainKey(conf, "every shipped configuration needs its unchanged-routing table");

        foreach (var server in ServerBlocks(ReadRepoFile(conf)))
        {
            foreach (var (path, expected) in UnchangedRouting[conf])
            {
                var selected = ServiceRouteExposureScanner.SelectLocation(server.Children!, path);
                selected.Should().NotBeNull($"'{path}' must still select a location in {conf}");
                selected!.Args[^1].Should().Be(expected, $"'{path}' must keep its routing in {conf}");
                ServiceRouteExposureScanner.Proxies(selected).Should().BeTrue($"'{path}' must still be forwarded in {conf}");
            }
        }
    }

    [Fact]
    public void Check_ShouldAccept_WhenTheConfigDeniesServiceRoutesAndRefusesDotSegments()
    {
        ServiceRouteExposureScanner.Check(GoodConfig).Should().BeEmpty();
    }

    [Fact]
    public void Check_ShouldFlag_WhenTheDenyLocationIsMissing()
    {
        var violations = ServiceRouteExposureScanner.Check(GoodConfig.Replace(Deny + "\n", "", StringComparison.Ordinal));

        violations.Should().Contain(v => v.Contains("has no deny location", StringComparison.Ordinal));
        violations.Should().Contain(v => v.Contains("is forwarded to http://api", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_ShouldFlag_WhenTheDenyPatternRequiresTheVersionSegment()
    {
        var versionRequired = Deny.Replace("^/api/(v[^/]*/)?(", "^/api/v[^/]*/(", StringComparison.Ordinal);

        var violations = ServiceRouteExposureScanner.Check(GoodConfig.Replace(Deny, versionRequired, StringComparison.Ordinal));

        violations.Should().Contain(v => v.Contains("'/api/internal/hub-audit' selects location '/api/'", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_ShouldFlag_WhenAnExactLocationForwardsAServiceRouteOutsideTheProbes()
    {
        var config = GoodConfig.Replace(
            "  location /api/ {",
            "  location = /api/v1/internal/agent-tenant/an-id-no-probe-uses { proxy_pass http://api; }\n  location /api/ {",
            StringComparison.Ordinal);

        ServiceRouteExposureScanner.Check(config).Should()
            .Contain(v => v.Contains("location '= /api/v1/internal/agent-tenant/an-id-no-probe-uses'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/api/v1/internal/agent-tenant/a")]
    [InlineData("/api/")]
    [InlineData("/API/V1/")]
    public void Check_ShouldFlag_WhenAStopPrefixLocationForwardsAServiceRouteOrAPrefixOfOne(string prefix)
    {
        var config = GoodConfig.Replace(
            "  location /hubs/ {",
            $"  location ^~ {prefix}x {{ proxy_pass http://api; }}\n  location ^~ {prefix} {{ proxy_pass http://api; }}\n  location /hubs/ {{",
            StringComparison.Ordinal);

        ServiceRouteExposureScanner.Check(config).Should()
            .Contain(v => v.Contains($"location '^~ {prefix}'", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_ShouldFlag_WhenANarrowProxyingRegexPrecedesTheDenyLocation()
    {
        var config = GoodConfig.Replace(
            Deny,
            "  location ~ ^/api/v1/internal/agent-tenant/fixed-agent$ { proxy_pass http://api; }\n" + Deny,
            StringComparison.Ordinal);

        ServiceRouteExposureScanner.Check(config).Should()
            .Contain(v => v.Contains("is not the deny location", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_ShouldFlag_WhenAProxyingRegexIsNestedInsideAPrefixLocation()
    {
        var config = GoodConfig.Replace(
            "  location /api/ { proxy_pass http://api; }",
            "  location /api/ { location ~ ^/api/v1/internal/ { proxy_pass http://api; } proxy_pass http://api; }",
            StringComparison.Ordinal);

        ServiceRouteExposureScanner.Check(config).Should()
            .Contain(v => v.Contains("is nested inside location '/api/'", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_ShouldFlag_WhenAServerBlockHasNoDotSegmentRefusal()
    {
        var config = GoodConfig + GoodConfig.Replace(Refusal + "\n", "", StringComparison.Ordinal).Replace("listen 80", "listen 443", StringComparison.Ordinal);

        ServiceRouteExposureScanner.Check(config).Should().ContainSingle()
            .Which.Should().Contain("server block (line 11) has no server-level 'if ($request_uri ~* ...) { return 404; }'");
    }

    [Fact]
    public void Check_ShouldFlag_WhenTheRefusalSitsInsideALocation()
    {
        var config = GoodConfig
            .Replace(Refusal + "\n", "", StringComparison.Ordinal)
            .Replace("  location /api/ { proxy_pass http://api; }", "  location /api/ {\n" + Refusal + "\n    proxy_pass http://api; }", StringComparison.Ordinal);

        ServiceRouteExposureScanner.Check(config).Should()
            .Contain(v => v.Contains("has no server-level 'if ($request_uri", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_ShouldFlag_WhenTheRefusalMatchesDotsOnlyLiterally()
    {
        var literalOnly = Refusal.Replace("(\\.|%2e){1,2}", "\\.{1,2}", StringComparison.Ordinal);

        var violations = ServiceRouteExposureScanner.Check(GoodConfig.Replace(Refusal, literalOnly, StringComparison.Ordinal));

        violations.Should().Contain(v => v.Contains("lets '/api/v1/internal//%2e%2e/hub-audit' through", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/api/v1/internal/hub-audit", "~*")]
    [InlineData("/API/V1/INTERNAL/HUB-AUDIT", "~*")]
    [InlineData("/api/v1/admin/queues", "/api/")]
    [InlineData("/hubs/platform", "/hubs/")]
    [InlineData("/healthz", "/health")]
    [InlineData("/index.html", "/")]
    public void SelectLocation_ShouldPickTheRegexOverAPlainPrefixAndTheLongestPrefixOtherwise(string path, string expected)
    {
        var server = ServerBlocks(GoodConfig).Single();

        var selected = ServiceRouteExposureScanner.SelectLocation(server.Children!, path);

        selected.Should().NotBeNull();
        selected!.Args[0].Should().Be(expected);
    }

    [Fact]
    public void SelectLocation_ShouldStopAtAnExactOrStopPrefixMatch_BeforeTheRegexes()
    {
        var config = GoodConfig.Replace(
            "  location /hubs/ {",
            "  location = /api/v1/internal/x { return 200; }\n  location ^~ /api/v1/csat/ { return 200; }\n  location /hubs/ {",
            StringComparison.Ordinal);
        var server = ServerBlocks(config).Single();

        ServiceRouteExposureScanner.SelectLocation(server.Children!, "/api/v1/internal/x")!.Args.Should().Equal("=", "/api/v1/internal/x");
        ServiceRouteExposureScanner.SelectLocation(server.Children!, "/api/v1/csat/responses/email")!.Args.Should().Equal("^~", "/api/v1/csat/");
        ServiceRouteExposureScanner.SelectLocation(server.Children!, "/api/v1/internal/y")!.Args[0].Should().Be("~*");
    }

    [Fact]
    public void ProtectedPaths_ShouldCoverEveryCaseVersionAndSuffixClass()
    {
        var paths = ServiceRouteExposureScanner.ProtectedPaths("id1");

        paths.Should().Contain(
        [
            "/api/v1/internal/agent-tenant/id1",
            "/api/internal/hub-audit",
            "/api/V1/Internal/Hub-Audit",
            "/API/V1/INTERNAL/USER-ACCESS/ID1/ID1",
            "/Api/V1/Csat/Responses/Email",
            "/api/CSAT/RESPONSES/SMS",
            "/api/v1.0/csat/responses/email",
            "/api/v2/internal/hub-audit/",
            "/api/v1/internal/agent-tenant/id1.",
        ]);
        paths.Should().NotContain(p => p.Contains("//", StringComparison.Ordinal), "nginx merges slashes before it matches");
        paths.Should().NotContain(p => p.Contains('%', StringComparison.Ordinal), "nginx decodes the path before it matches");
    }

    private static List<NginxDirective> ServerBlocks(string config) =>
        NginxAccessLogScanner.Descendants(NginxAccessLogScanner.Parse(config))
            .Where(d => d.Name == "server" && d.Children is not null)
            .ToList();

    private static string ReadRepoFile(string relativePath)
    {
        var path = Path.Join(Directory.GetParent(TestTreeSource.TestsRoot())!.FullName, relativePath);
        File.Exists(path).Should().BeTrue($"the configuration must exist at {path}");
        return File.ReadAllText(path);
    }
}
