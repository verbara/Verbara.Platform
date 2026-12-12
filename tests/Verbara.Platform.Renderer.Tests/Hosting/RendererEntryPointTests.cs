using System.Reflection;
using Verbara.Platform.Core.Hosting;

namespace Verbara.Platform.Renderer.Tests.Hosting;

/// <summary>
/// The renderer's <c>Program.cs</c> catches a failure before the host serves only when the renderer is the process's
/// entry (<see cref="HostStartupExit.IsProcessEntry"/>, hosts-refused-start-exit-cleanly), and then exits 1 with the
/// failure written to standard error. These tests run that entry point in this process, so coverage sees both sides of
/// the filter; the same behaviour as a separate process is pinned by Core.Tests' <c>HostStartupExitProcessTests</c>.
/// </summary>
public sealed class RendererEntryPointTests
{
    // TEST-NET-3 (RFC 5737): no machine owns it, so binding to it fails with "Cannot assign requested address".
    private static readonly string[] UnassignableAddress = ["--urls", "http://203.0.113.7:0"];

    private const string HostName = "Verbara.Platform.Renderer";

    [Fact]
    public async Task Main_ShouldReturnOneAndWriteTheFailureInFull_WhenTheRendererIsTheEntryAndCannotBindItsAddress()
    {
        using var error = new StringWriter();

        var exitCode = await RunEntryPointAsync(UnassignableAddress, error, asProcessEntry: true);

        exitCode.Should().Be(HostStartupExit.ExitCode, error.ToString());
        error.ToString().Should().StartWith(HostStartupExit.FailedPrefix(HostName))
            .And.Contain("   at ", "a failure that is not a refusal keeps its stack");
    }

    [Fact]
    public async Task Main_ShouldLetTheFailureEscape_WhenTheRendererIsNotTheProcessEntry()
    {
        using var error = new StringWriter();

        var run = () => RunEntryPointAsync(UnassignableAddress, error, asProcessEntry: false);

        await run.Should().ThrowAsync<Exception>("a test host that runs the entry point must see why the start failed");
        error.ToString().Should().NotContain(HostStartupExit.FailedPrefix(HostName));
    }

    /// <summary>
    /// Runs the renderer's entry point with <paramref name="args"/> and standard error sent to
    /// <paramref name="error"/>; with <paramref name="asProcessEntry"/> the renderer stands in as the process's entry
    /// assembly while it runs. Both are restored before this returns.
    /// </summary>
    private static async Task<int> RunEntryPointAsync(string[] args, TextWriter error, bool asProcessEntry)
    {
        var renderer = typeof(Program).Assembly;
        var entryPoint = renderer.EntryPoint;
        entryPoint.Should().NotBeNull("the renderer is an executable");

        var originalEntry = Assembly.GetEntryAssembly();
        var originalError = Console.Error;
        Console.SetError(error);
        if (asProcessEntry)
            Assembly.SetEntryAssembly(renderer);
        try
        {
            // The compiler's synchronous wrapper blocks on the asynchronous Main: run it off the test's thread.
            return await Task.Run(() => (int)entryPoint!.Invoke(
                null, BindingFlags.DoNotWrapExceptions, binder: null, [args], culture: null)!);
        }
        finally
        {
            if (asProcessEntry)
                Assembly.SetEntryAssembly(originalEntry);
            Console.SetError(originalError);
        }
    }
}
