using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Verbara.Platform.Core.Hosting;

namespace Verbara.Platform.Api.Tests;

/// <summary>
/// api-startup-refusal-exits-cleanly: what the Api writes, and which code it returns, when it fails before its host
/// serves. The process-level behaviour is in <see cref="ApiStartupExitProcessTests"/>.
/// </summary>
public sealed class ApiStartupExitTests
{
    [Fact]
    public void Report_ShouldWriteOneLineAndReturnOne_WhenTheFailureIsAStartupRefusal()
    {
        using var error = new StringWriter();

        var code = ApiStartupExit.Report(
            new StartupRefusalException("Production configuration errors:\n  - A must be set\n  - B must not be '*'"),
            error);

        code.Should().Be(1);
        error.ToString().TrimEnd().Should().Be(
            "Verbara.Platform.Api refused to start: Production configuration errors: - A must be set - B must not be '*'");
    }

    [Fact]
    public void Report_ShouldWriteOneLine_WhenAnOptionFailedItsStartValidation()
    {
        using var error = new StringWriter();
        var failure = new OptionsValidationException("Opts", typeof(object), ["Section:Key must be a whole number."]);

        ApiStartupExit.Report(failure, error).Should().Be(1);

        error.ToString().TrimEnd().Should().Be(
            "Verbara.Platform.Api refused to start: Section:Key must be a whole number.");
    }

    [Fact]
    public void Report_ShouldWriteEveryReasonOnOneLine_WhenSeveralOptionsFailedTheirStartValidation()
    {
        using var error = new StringWriter();
        var failure = new AggregateException(
            new OptionsValidationException("A", typeof(object), ["A:Key must be a whole number."]),
            new OptionsValidationException("B", typeof(object), ["B:Key must be true or false."]));

        ApiStartupExit.Report(failure, error).Should().Be(1);

        error.ToString().TrimEnd().Should().Be(
            "Verbara.Platform.Api refused to start: A:Key must be a whole number. B:Key must be true or false.");
    }

    [Fact]
    public void IsRefusal_ShouldBeFalse_WhenAnAggregateHoldsAFailureThatIsNotARefusal()
    {
        var failure = new AggregateException(
            new OptionsValidationException("A", typeof(object), ["A:Key must be a whole number."]),
            new InvalidOperationException("the store could not be reached"));

        ApiStartupExit.IsRefusal(failure).Should().BeFalse("a mixed aggregate may hold a defect, so it is written in full");
        ApiStartupExit.IsRefusal(new AggregateException()).Should().BeFalse();
    }

    [Fact]
    public void Report_ShouldWriteTheExceptionInFull_WhenTheFailureIsNotARefusal()
    {
        using var error = new StringWriter();
        Exception failure;
        try
        {
            throw new InvalidOperationException("the store could not be reached");
        }
        catch (InvalidOperationException thrown)
        {
            failure = thrown;
        }

        ApiStartupExit.Report(failure, error).Should().Be(1);

        var text = error.ToString();
        text.Should().StartWith("Verbara.Platform.Api failed to start: System.InvalidOperationException: " +
            "the store could not be reached");
        text.Should().Contain("   at ", "a failure that is not a refusal keeps its stack");
    }

    [Fact]
    public void ExitCode_ShouldBeTheCodeStopUnlessBoundSets_WhenTheStartedHostIsRefused()
    {
        int? setCode = null;
        var server = new BoundServer("http://127.0.0.1:5000");
        using var lifetime = new StoppingLifetime();

        InternalListenerPolicy.StopUnlessBound(
            server, internalPort: null, lifetime, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            code => setCode = code);

        setCode.Should().Be(ApiStartupExit.ExitCode, "one code for a refused start, before or after the host serves");
    }

    [Fact]
    public void StartupRefusalException_ShouldBeAnInvalidOperationException_WhenHostTestsExpectTheOldType()
    {
        new StartupRefusalException("x").Should().BeAssignableTo<InvalidOperationException>();
    }

    [Fact]
    public void IsEntry_ShouldBeTrueOnlyForTheApiAssembly_WhenAskedAboutTheEntryAssembly()
    {
        ApiStartupExit.IsEntry(typeof(Program).Assembly).Should().BeTrue();
        ApiStartupExit.IsEntry(typeof(ApiStartupExitTests).Assembly).Should().BeFalse();
        ApiStartupExit.IsEntry(null).Should().BeFalse();
    }

    [Fact]
    public void IsProcessEntry_ShouldBeFalse_WhenATestHostRunsTheApi()
    {
        ApiStartupExit.IsProcessEntry.Should().BeFalse(
            "a test host runs Program by reflection, so a start failure must escape to the test");
    }

    private sealed class BoundServer(params string[] addresses) : Microsoft.AspNetCore.Hosting.Server.IServer
    {
        public Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = Create(addresses);

        public Task StartAsync<TContext>(
            Microsoft.AspNetCore.Hosting.Server.IHttpApplication<TContext> application,
            CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }

        private static Microsoft.AspNetCore.Http.Features.FeatureCollection Create(string[] addresses)
        {
            var features = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
            var feature = new Microsoft.AspNetCore.Hosting.Server.Features.ServerAddressesFeature();
            foreach (var address in addresses)
                feature.Addresses.Add(address);
            features.Set<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>(feature);
            return features;
        }
    }

    private sealed class StoppingLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }
}
