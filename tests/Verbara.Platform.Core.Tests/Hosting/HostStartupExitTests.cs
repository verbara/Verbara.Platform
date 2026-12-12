using Microsoft.Extensions.Options;
using Verbara.Platform.Core.Hosting;

namespace Verbara.Platform.Core.Tests.Hosting;

/// <summary>
/// hosts-refused-start-exit-cleanly: what any Platform host writes, and which code it returns, when it fails before it
/// serves. The process-level behaviour of the Realtime, mail and renderer hosts is in
/// <see cref="HostStartupExitProcessTests"/>; the Api's binding is tested in the Api suite.
/// </summary>
public sealed class HostStartupExitTests
{
    [Theory]
    [InlineData("Verbara.Platform.Realtime")]
    [InlineData("Verbara.Platform.Mail")]
    public void Report_ShouldWriteOneLineUnderTheHostName_WhenTheFailureIsAStartupRefusal(string host)
    {
        using var error = new StringWriter();

        var code = HostStartupExit.Report(host, new StartupRefusalException("A is required\n  for B."), error);

        code.Should().Be(1);
        error.ToString().TrimEnd().Should().Be($"{host} refused to start: A is required for B.");
    }

    [Fact]
    public void Report_ShouldWriteEveryReasonOnOneLine_WhenSeveralOptionsFailedTheirStartValidation()
    {
        using var error = new StringWriter();
        var failure = new AggregateException(
            new OptionsValidationException("A", typeof(object), ["A:Key is required."]),
            new StartupRefusalException("B:Key is required."));

        HostStartupExit.Report("Host", failure, error).Should().Be(HostStartupExit.ExitCode);

        error.ToString().TrimEnd().Should().Be("Host refused to start: A:Key is required. B:Key is required.");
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

        HostStartupExit.Report("Host", failure, error).Should().Be(1);

        var text = error.ToString();
        text.Should().StartWith("Host failed to start: System.InvalidOperationException: the store could not be reached");
        text.Should().Contain("   at ", "a failure that is not a refusal keeps its stack");
    }

    [Fact]
    public void IsRefusal_ShouldBeFalse_WhenAnAggregateHoldsAFailureThatIsNotARefusal()
    {
        HostStartupExit.IsRefusal(new AggregateException(
            new StartupRefusalException("x"), new InvalidOperationException("y"))).Should().BeFalse();
        HostStartupExit.IsRefusal(new AggregateException()).Should().BeFalse();
        HostStartupExit.IsRefusal(new InvalidOperationException("x")).Should().BeFalse();
    }

    [Fact]
    public void Report_ShouldThrow_WhenTheHostNameIsBlank()
    {
        var act = () => HostStartupExit.Report(" ", new StartupRefusalException("x"), TextWriter.Null);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void IsEntry_ShouldBeTrueOnlyForTheHostAssembly_WhenAskedAboutTheEntryAssembly()
    {
        var host = typeof(HostStartupExit).Assembly;

        HostStartupExit.IsEntry(host, host).Should().BeTrue();
        HostStartupExit.IsEntry(typeof(HostStartupExitTests).Assembly, host).Should().BeFalse();
        HostStartupExit.IsEntry(null, host).Should().BeFalse();
    }

    [Fact]
    public void IsProcessEntry_ShouldBeFalse_WhenATestHostRunsTheCode()
    {
        HostStartupExit.IsProcessEntry(typeof(HostStartupExit).Assembly).Should().BeFalse(
            "the test runner is the entry, so a host run by a test lets its start failure escape");
    }

    [Fact]
    public void StartupRefusalException_ShouldBeAnInvalidOperationException_WhenCallersExpectTheOldType()
    {
        new StartupRefusalException("x").Should().BeAssignableTo<InvalidOperationException>();
        new StartupRefusalException().Message.Should().NotBeNull();
        new StartupRefusalException("x", new InvalidOperationException("inner")).InnerException.Should().NotBeNull();
    }
}
