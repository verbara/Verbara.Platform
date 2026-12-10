using System.Text.RegularExpressions;

namespace Verbara.Platform.Governance.Tests;

/// <summary>
/// service-routes-listen-inside (design D12, task 1.2): the Api serves a service route only on a connection whose
/// <c>Connection.LocalPort</c> is its internal port. Tests set that port on purpose (TestServer reports 0); production
/// code never may, or any request could be made to look like it arrived on the internal port. This guard fails when a
/// file under <c>src/</c> assigns <c>Connection.LocalPort</c>.
/// </summary>
public sealed partial class LocalPortAssignmentGuardTests
{
    [GeneratedRegex(@"\.\s*LocalPort\s*(?:=(?!=)|\?\?=)", RegexOptions.CultureInvariant)]
    private static partial Regex Assignment();

    /// <summary>Each line of <paramref name="text"/> that assigns a <c>LocalPort</c>, as <c>file:line</c>.</summary>
    internal static IEnumerable<string> Assignments(string text, string file)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var code = lines[i];
            var comment = code.IndexOf("//", StringComparison.Ordinal);
            if (comment >= 0)
                code = code[..comment];
            if (Assignment().IsMatch(code))
                yield return $"{file}:{i + 1}: {lines[i].Trim()}";
        }
    }

    private static IEnumerable<string> ScanTree(string folder)
    {
        var root = TestTreeSource.RepoRoot();
        return Directory.EnumerateFiles(Path.Join(root, folder), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(s => s is "bin" or "obj"))
            .SelectMany(f => Assignments(File.ReadAllText(f), Path.GetRelativePath(root, f).Replace('\\', '/')));
    }

    [Fact]
    public void SourceTree_ShouldAssignNoConnectionLocalPort_WhenScanned()
    {
        string.Join(Environment.NewLine, ScanTree("src")).Should().BeEmpty(
            "only test code may set Connection.LocalPort; in src/ it would let any request pass the internal-port check");
    }

    [Fact]
    public void Scan_ShouldFindTheTestHelpersAssignment_WhenReadingTheTestsTree()
    {
        ScanTree("tests").Should().Contain(a => a.Contains("InternalPortRequests.cs", StringComparison.Ordinal),
            "the scan must see the assignment the test-only helper makes, or it proves nothing about src/");
    }

    [Theory]
    [InlineData("ctx.Connection.LocalPort = 5001;")]
    [InlineData("context.Connection.LocalPort=port;")]
    [InlineData("http.Connection . LocalPort ??= 5001;")]
    [InlineData("connection.LocalPort = internalPort; // set it")]
    public void Assignments_ShouldFindTheLine_WhenItAssignsLocalPort(string line)
    {
        Assignments(line, "src/X.cs").Should().ContainSingle().Which.Should().StartWith("src/X.cs:1:");
    }

    [Theory]
    [InlineData("if (ctx.Connection.LocalPort == internalPort)")]
    [InlineData("var port = ctx.Connection.LocalPort;")]
    [InlineData("// ctx.Connection.LocalPort = 5001;")]
    [InlineData("return context.Connection.LocalPort != port;")]
    public void Assignments_ShouldFindNothing_WhenTheLineOnlyReadsLocalPort(string line)
    {
        Assignments(line, "src/X.cs").Should().BeEmpty();
    }
}
