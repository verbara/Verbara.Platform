namespace Verbara.Platform.Architecture.Tests;

/// <summary>
/// service-routes-listen-inside, spec "Service routes answer only on the internal port": the port fence answers 421
/// before tenant resolution, rate limiting, authentication, the tenant boundary, tenant status and the licence gate,
/// and after <c>UseRouting()</c> (it reads the endpoint's service-route metadata). The behavioural tests pin only the
/// licence ordering, so this guard reads the order of the calls in the Api's <c>Program.cs</c>, with comments removed
/// (the middleware names also appear in the order comments there).
/// </summary>
public sealed class ServiceRouteFenceOrderArchTests
{
    private const string Fence = "app.UseMiddleware<ServiceRouteFenceMiddleware>();";
    private const string Routing = "app.UseRouting();";

    private static readonly string[] AfterFence =
    [
        "app.UseMiddleware<TenantResolutionMiddleware>();",
        "app.UseTenantRequestRateLimiting();",
        "app.UseAuthentication();",
        "app.UseMiddleware<TenantBoundaryValidationMiddleware>();",
        "app.UseMiddleware<TenantStatusMiddleware>();",
        "app.UseMiddleware<LicenseGateMiddleware>();",
    ];

    [Fact]
    public void ProgramCs_ShouldRunTheFenceAfterRoutingAndBeforeTenantAndAuthStages_WhenTheApiPipelineIsBuilt()
    {
        var source = File.ReadAllText(Path.Combine(SourceTreeSource.SrcRoot(), "Verbara.Platform.Api", "Program.cs"));

        OrderViolations(source).Should().BeEmpty();
    }

    [Fact]
    public void OrderViolations_ShouldNameTheStage_WhenTheFenceRunsAfterAuthentication()
    {
        var source = string.Join('\n',
            Routing,
            "app.UseMiddleware<TenantResolutionMiddleware>();",
            "app.UseTenantRequestRateLimiting();",
            "app.UseAuthentication();",
            Fence,
            "app.UseMiddleware<TenantBoundaryValidationMiddleware>();",
            "app.UseMiddleware<TenantStatusMiddleware>();",
            "app.UseMiddleware<LicenseGateMiddleware>();");

        OrderViolations(source).Should().HaveCount(3)
            .And.Contain(v => v.Contains("TenantResolutionMiddleware", StringComparison.Ordinal))
            .And.Contain(v => v.Contains("UseAuthentication", StringComparison.Ordinal));
    }

    [Fact]
    public void OrderViolations_ShouldFlag_WhenTheFenceRunsBeforeRoutingOrACallIsOnlyInAComment()
    {
        var beforeRouting = string.Join('\n', new[] { Fence, Routing }.Concat(AfterFence));
        var commented = string.Join('\n', new[] { Routing, "// " + Fence }.Concat(AfterFence));

        OrderViolations(beforeRouting).Should().ContainSingle().Which.Should().Contain("UseRouting");
        OrderViolations(commented).Should().ContainSingle().Which.Should().Contain("ServiceRouteFenceMiddleware");
    }

    /// <summary>Why the order of <paramref name="source"/> is wrong; empty when the fence sits where it must.</summary>
    internal static List<string> OrderViolations(string source)
    {
        var code = string.Join('\n', source.Split('\n').Select(StripComment));
        var violations = new List<string>();
        var fence = SingleIndex(code, Fence, violations);
        var routing = SingleIndex(code, Routing, violations);
        if (fence < 0)
            return violations;
        if (routing >= 0 && routing > fence)
            violations.Add($"{Fence} runs before {Routing} (it reads the endpoint's metadata, so it runs after it)");
        foreach (var stage in AfterFence)
        {
            var at = SingleIndex(code, stage, violations);
            if (at >= 0 && at < fence)
                violations.Add($"{stage} runs before {Fence} (the 421 must come first)");
        }

        return violations;
    }

    private static int SingleIndex(string code, string call, List<string> violations)
    {
        var first = code.IndexOf(call, StringComparison.Ordinal);
        if (first < 0)
        {
            violations.Add($"{call} not found outside comments");
            return -1;
        }

        if (code.IndexOf(call, first + call.Length, StringComparison.Ordinal) >= 0)
        {
            violations.Add($"{call} appears more than once; the order is ambiguous");
            return -1;
        }

        return first;
    }

    private static string StripComment(string line)
    {
        var at = line.IndexOf("//", StringComparison.Ordinal);
        return at >= 0 ? line[..at] : line;
    }
}
