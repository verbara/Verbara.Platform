using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Verbara.Platform.Governance.Tests;

/// <summary>
/// A tracked compose stack with a front door, and every overlay layered on one, publishes the Api's own port and
/// any load balancer in front of it (a service that mounts <c>nginx-loadbalancer.conf</c>) on the host loopback
/// only, so the front door is the only way in from another host. A front door is a service that mounts
/// <c>nginx-gateway.conf</c> or runs the published Web image (<c>ghcr.io/verbara/platform/web</c>), whose nginx
/// serves the console and forwards <c>/api/</c>; the verified stack has only the latter. The compose files are discovered
/// with <c>git ls-files</c>, never listed by hand, and each must be classified in <see cref="Classification"/> as a
/// base stack or as an overlay on a named base; an unclassified file fails, so a new overlay is covered the
/// day it is added. Includes liveness self-tests on fixture stacks.
/// </summary>
public sealed partial class ComposeApiPortBindingTests
{
    private const string GatewayConf = "nginx-gateway.conf";
    private const string LoadBalancerConf = "nginx-loadbalancer.conf";
    private const string WebImage = "ghcr.io/verbara/platform/web";

    /// <summary>Each tracked compose file: <c>null</c> for a base stack, otherwise the base file it is layered on.</summary>
    private static readonly Dictionary<string, string?> Classification = new(StringComparer.Ordinal)
    {
        ["docker-compose.yml"] = null,
        ["docker/docker-compose.full.yml"] = null,
        ["docker/demo/docker-compose.demo.yml"] = null,
        ["docker/docker-compose.production.yml"] = null,
        ["docker/docker-compose.reference-smb.yml"] = null,
        ["docker/docker-compose.verified.yml"] = null,
        ["docker/docker-compose.loadtest.yml"] = null,
        ["docker/docker-compose.observability.yml"] = null,
        ["docker/docker-compose.scale.yml"] = "docker/docker-compose.full.yml",
        ["docker/docker-compose.smb.yml"] = "docker/docker-compose.full.yml",
        ["docker/smoke/docker-compose.smoke-override.yml"] = "docker/demo/docker-compose.demo.yml",
        ["docker/docker-compose.coturn.yml"] = "docker/docker-compose.reference-smb.yml",
        ["docker/docker-compose.soak-aot.yml"] = "docker/docker-compose.loadtest.yml",
    };

    [Fact]
    public void ShippedStacks_ShouldPublishTheApiOnlyOnLoopback_WhenAFrontDoorFrontsThem()
    {
        var files = TrackedComposeFiles().ToDictionary(f => f, f => File.ReadAllText(RepoPath(f)), StringComparer.Ordinal);

        files.Should().ContainKeys(
            ["docker/docker-compose.full.yml", "docker/docker-compose.scale.yml", "docker/docker-compose.verified.yml"],
            "the discovery must reach the tracked compose files; finding fewer means it broke");
        IsFronted("docker/docker-compose.verified.yml", files.ToDictionary(
                f => f.Key, f => ForwardedHeadersTopologyTests.ServiceBlocks(f.Value), StringComparer.Ordinal), Classification)
            .Should().BeTrue("the verified stack is fronted by the Web image, so the loopback rule must reach it");

        string.Join(Environment.NewLine, Check(files, Classification)).Should().BeEmpty(
            "another host must reach the Api only through the front door, which answers 404 for the service routes; " +
            "an operator who needs the port elsewhere writes a 'ports: !override' and accepts the exposure");
    }

    [Fact]
    public void Check_ShouldAccept_WhenTheApiAndTheBalancerPublishOnLoopback()
    {
        var files = Fixture(
            api: "      - \"127.0.0.1:5000:5000\"\n",
            overlay: "  nginx-lb:\n    image: nginx\n    ports:\n      - \"127.0.0.1:5000:80\"\n    volumes:\n      - ./nginx-loadbalancer.conf:/etc/nginx/conf.d/default.conf:ro\n");

        Check(files, FixtureClassification).Should().BeEmpty();
    }

    [Fact]
    public void Check_ShouldFlag_WhenAGatewayBasePublishesTheApiOnEveryInterface()
    {
        Check(Fixture(api: "      - \"5000:5000\"\n"), FixtureClassification).Should().ContainSingle()
            .Which.Should().Contain("base.yml: service 'platform-api' publishes '5000:5000'");
    }

    [Fact]
    public void Check_ShouldFlag_WhenAWebImageFrontedBasePublishesTheApiOnEveryInterface()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["base.yml"] = WebFrontedBase("      - \"5000:5000\"\n"),
        };

        Check(files, FixtureClassification).Should().ContainSingle()
            .Which.Should().Contain("base.yml: service 'platform-api' publishes '5000:5000'");
    }

    [Fact]
    public void Check_ShouldAccept_WhenAWebImageFrontedBasePublishesTheApiOnLoopback()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["base.yml"] = WebFrontedBase("      - \"127.0.0.1:5000:5000\"\n"),
        };

        Check(files, FixtureClassification).Should().BeEmpty();
    }

    [Fact]
    public void Check_ShouldAccept_WhenNoFrontDoorRunsInTheStack()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["base.yml"] = "services:\n  platform-api:\n    image: api\n    ports:\n      - \"5000:5000\"\n",
        };

        Check(files, FixtureClassification).Should().BeEmpty();
    }

    [Fact]
    public void Check_ShouldFlag_WhenAnOverlayBalancerPublishesOnEveryInterface()
    {
        var files = Fixture(
            api: "      - \"127.0.0.1:5000:5000\"\n",
            overlay: "  nginx-lb:\n    image: nginx\n    ports:\n      - \"5000:80\"\n    volumes:\n      - ./nginx-loadbalancer.conf:/etc/nginx/conf.d/default.conf:ro\n");

        Check(files, FixtureClassification).Should().ContainSingle()
            .Which.Should().Contain("overlay.yml: service 'nginx-lb' publishes '5000:80'");
    }

    [Fact]
    public void Check_ShouldFlag_WhenAnOverlayOnAGatewayStackAddsAnApiPort()
    {
        var files = Fixture(
            api: "      - \"127.0.0.1:5000:5000\"\n",
            overlay: "  platform-api:\n    ports:\n      - \"5000:5000\"\n");

        Check(files, FixtureClassification).Should().ContainSingle()
            .Which.Should().Contain("overlay.yml: service 'platform-api' publishes '5000:5000'");
    }

    [Fact]
    public void Check_ShouldFlag_WhenAComposeFileIsNotClassified()
    {
        var files = Fixture(api: "      - \"127.0.0.1:5000:5000\"\n");
        files["new-overlay.yml"] = "services:\n  platform-api:\n    environment:\n      A: b\n";

        Check(files, FixtureClassification).Should().ContainSingle()
            .Which.Should().Contain("new-overlay.yml is not classified");
    }

    [Fact]
    public void Check_ShouldFlag_WhenAPartialApiServiceIsClassifiedAsABase()
    {
        var files = Fixture(api: "      - \"127.0.0.1:5000:5000\"\n", overlay: "  platform-api:\n    environment:\n      A: b\n");
        var classification = new Dictionary<string, string?>(FixtureClassification) { ["overlay.yml"] = null };

        Check(files, classification).Should().ContainSingle()
            .Which.Should().Contain("overlay.yml is classified as a base, but its 'platform-api' has neither image: nor build:");
    }

    [Theory]
    [InlineData("127.0.0.1:5000:5000", true)]
    [InlineData("[::1]:5000:5000", true)]
    [InlineData("5000:5000", false)]
    [InlineData("0.0.0.0:5000:5000", false)]
    [InlineData("5000", false)]
    [InlineData("${API_BIND:-127.0.0.1}:5000:5000", false)]
    public void IsLoopback_ShouldAcceptOnlyAFixedLoopbackHostAddress(string entry, bool expected)
    {
        IsLoopback(entry).Should().Be(expected);
    }

    [Fact]
    public void Ports_ShouldReadListInlineResetAndOverrideForms()
    {
        Ports("    ports:\n      - \"5000:5000\"\n      - 9000:9000 # admin\n").Should().Equal("5000:5000", "9000:9000");
        Ports("    ports: [\"9000:9000\", \"9001:9001\"]\n").Should().Equal("9000:9000", "9001:9001");
        Ports("    ports: !reset []\n").Should().BeEmpty();
        Ports("    ports: !override\n      - \"127.0.0.1:5000:5000\"\n").Should().Equal("127.0.0.1:5000:5000");
    }

    private static readonly Dictionary<string, string?> FixtureClassification = new(StringComparer.Ordinal)
    {
        ["base.yml"] = null,
        ["overlay.yml"] = "base.yml",
    };

    private static string WebFrontedBase(string api) =>
        "services:\n" +
        "  platform-api:\n" +
        "    image: api\n" +
        "    ports:\n" + api +
        "  platform-web:\n" +
        "    image: ghcr.io/verbara/platform/web@sha256:REPLACE_WITH_WEB_MANIFEST_LIST_DIGEST\n" +
        "    ports:\n" +
        "      - \"8080:80\"\n";

    private static Dictionary<string, string> Fixture(string api, string? overlay = null)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["base.yml"] =
                "services:\n" +
                "  platform-api:\n" +
                "    image: api\n" +
                "    ports:\n" + api +
                "  nginx-gateway:\n" +
                "    image: nginx:1.27-alpine\n" +
                "    volumes:\n" +
                "      - ./nginx-gateway.conf:/etc/nginx/conf.d/default.conf:ro\n",
        };
        if (overlay is not null)
            files["overlay.yml"] = "services:\n" + overlay;
        return files;
    }

    /// <summary>Every way the stacks let another host reach the Api around the front door; empty when none.</summary>
    internal static List<string> Check(IReadOnlyDictionary<string, string> files, IReadOnlyDictionary<string, string?> classification)
    {
        var violations = new List<string>();
        var services = files.ToDictionary(f => f.Key, f => ForwardedHeadersTopologyTests.ServiceBlocks(f.Value), StringComparer.Ordinal);

        foreach (var file in files.Keys.Order(StringComparer.Ordinal))
        {
            if (!classification.TryGetValue(file, out var baseFile))
            {
                violations.Add($"{file} is not classified: add it to the classification table as a base stack or as an overlay on its base.");
                continue;
            }

            if (baseFile is null
                && services[file].TryGetValue("platform-api", out var api)
                && !ImageOrBuild().IsMatch(api))
            {
                violations.Add($"{file} is classified as a base, but its 'platform-api' has neither image: nor build:, so it is an overlay.");
                continue;
            }

            if (!IsFronted(file, services, classification))
                continue;

            foreach (var (service, block) in services[file])
            {
                if (service != "platform-api" && !block.Contains(LoadBalancerConf, StringComparison.Ordinal))
                    continue;
                foreach (var entry in Ports(block).Where(e => !IsLoopback(e)))
                {
                    violations.Add(
                        $"{file}: service '{service}' publishes '{entry}' on every host interface; publish it as " +
                        "'127.0.0.1:<host>:<container>' so other hosts reach the Api only through the front door.");
                }
            }
        }

        return violations;
    }

    /// <summary>Whether the file, or a base it is layered on, runs a front door: the gateway or the Web image.</summary>
    private static bool IsFronted(
        string file, Dictionary<string, Dictionary<string, string>> services, IReadOnlyDictionary<string, string?> classification)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? current = file;
        while (current is not null && seen.Add(current))
        {
            if (services.TryGetValue(current, out var blocks)
                && blocks.Values.Any(b => b.Contains(GatewayConf, StringComparison.Ordinal) || RunsWebImage(b)))
            {
                return true;
            }

            current = classification.TryGetValue(current, out var next) ? next : null;
        }

        return false;
    }

    /// <summary>The published port entries of one service block, in each compose form the repository uses.</summary>
    internal static List<string> Ports(string serviceBlock)
    {
        var entries = new List<string>();
        var lines = serviceBlock.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var header = PortsHeader().Match(lines[i]);
            if (!header.Success)
                continue;

            var rest = header.Groups["rest"].Value.Trim();
            if (rest.StartsWith('['))
            {
                entries.AddRange(InlineEntry().Matches(rest).Select(m => m.Groups["value"].Value));
                continue;
            }

            for (var j = i + 1; j < lines.Length; j++)
            {
                var item = ListItem().Match(lines[j]);
                if (item.Success)
                {
                    entries.Add(item.Groups["value"].Value);
                    continue;
                }

                if (lines[j].TrimStart().StartsWith('#') || string.IsNullOrWhiteSpace(lines[j]))
                    continue;
                break;
            }
        }

        return entries;
    }

    private static bool RunsWebImage(string serviceBlock) =>
        ImageLine().Matches(serviceBlock).Any(m => m.Groups["ref"].Value.StartsWith(WebImage, StringComparison.Ordinal)
            && m.Groups["ref"].Value.Length > WebImage.Length
            && m.Groups["ref"].Value[WebImage.Length] is ':' or '@');

    internal static bool IsLoopback(string entry) =>
        entry.StartsWith("127.0.0.1:", StringComparison.Ordinal) || entry.StartsWith("[::1]:", StringComparison.Ordinal);

    private static List<string> TrackedComposeFiles()
    {
        var start = new ProcessStartInfo("git", ["ls-files", "-z"])
        {
            WorkingDirectory = RepoPath(""),
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var git = Process.Start(start)!;
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        git.ExitCode.Should().Be(0, "git ls-files must list the tracked compose files");
        // The patterns ComposeNginxUpstreamTests scans: docker-compose*.y*ml at the root and anywhere under docker/.
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(f => ComposeFileName().IsMatch(f))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static string RepoPath(string relativePath) =>
        Path.Join(Directory.GetParent(TestTreeSource.TestsRoot())!.FullName, relativePath);

    [GeneratedRegex(@"^(docker/(.+/)?)?docker-compose[^/]*\.ya?ml$")]
    private static partial Regex ComposeFileName();

    [GeneratedRegex(@"^\s*(image|build):", RegexOptions.Multiline)]
    private static partial Regex ImageOrBuild();

    [GeneratedRegex("""^\s+image:\s*["']?(?<ref>[^"'\s#]+)""", RegexOptions.Multiline)]
    private static partial Regex ImageLine();

    [GeneratedRegex(@"^\s+ports:(?<rest>.*)$")]
    private static partial Regex PortsHeader();

    [GeneratedRegex("""^\s+-\s*["']?(?<value>[^"'\s#]+)["']?""")]
    private static partial Regex ListItem();

    [GeneratedRegex("""["']?(?<value>[^"',\[\]\s]+)["']?""")]
    private static partial Regex InlineEntry();
}
