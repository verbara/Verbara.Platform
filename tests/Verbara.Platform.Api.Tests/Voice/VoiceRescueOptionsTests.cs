using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Verbara.Platform.Api.Services;

namespace Verbara.Platform.Api.Tests.Voice;

/// <summary>
/// rescue-callback-follows-the-dial-outcome task 1.4: the <c>VoiceRescue</c> host options (design D2, D3, D5, D8, D11),
/// bound without the reflection binder and validated at startup. Defaults: retry delays 1 min and 5 min, outcome
/// margin 30 s, rescue window 10 min, hangup-cause wait 2 s (task 0.5: measured gap at most 0.264 ms), row settle 5 s.
/// The host cases start the real <c>Program</c>.
/// </summary>
public sealed class VoiceRescueOptionsTests
{
    [Fact]
    public void VoiceRescueOptions_ShouldCarryTheDesignDefaults_WhenNothingIsConfigured()
    {
        var options = new VoiceRescueOptions();

        options.RetryDelays.Should().Equal(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        options.OutcomeMargin.Should().Be(TimeSpan.FromSeconds(30));
        options.RescueWindow.Should().Be(TimeSpan.FromMinutes(10));
        options.HangupCauseWait.Should().Be(TimeSpan.FromSeconds(2));
        options.RowSettle.Should().Be(TimeSpan.FromSeconds(5));
        options.OutcomeApplyRetryDelays.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Keys_ShouldBeTheDesignNames_WhenADeployerWritesThem()
    {
        VoiceRescueOptionsSetup.SectionName.Should().Be("VoiceRescue");
        VoiceRescueOptionsSetup.RetryDelaysKey.Should().Be("VoiceRescue:RetryDelays");
        VoiceRescueOptionsSetup.OutcomeMarginKey.Should().Be("VoiceRescue:OutcomeMargin");
        VoiceRescueOptionsSetup.RescueWindowKey.Should().Be("VoiceRescue:RescueWindow");
        VoiceRescueOptionsSetup.HangupCauseWaitKey.Should().Be("VoiceRescue:HangupCauseWait");
        VoiceRescueOptionsSetup.RowSettleKey.Should().Be("VoiceRescue:RowSettle");
        VoiceRescueOptionsSetup.OutcomeApplyRetryDelaysKey.Should().Be("VoiceRescue:OutcomeApplyRetryDelays");
    }

    [Fact]
    public void Bind_ShouldReadEveryKey_WhenTheSectionSetsThem()
    {
        var options = new VoiceRescueOptions();

        VoiceRescueOptionsSetup.Bind(Section(new Dictionary<string, string?>
        {
            ["VoiceRescue:RetryDelays:0"] = "00:00:30",
            ["VoiceRescue:RetryDelays:1"] = "00:30:00",
            ["VoiceRescue:OutcomeMargin"] = "00:00:45",
            ["VoiceRescue:RescueWindow"] = "00:20:00",
            ["VoiceRescue:HangupCauseWait"] = "00:00:10",
            ["VoiceRescue:RowSettle"] = "00:00:01",
            ["VoiceRescue:OutcomeApplyRetryDelays:0"] = "00:00:00.5",
            ["VoiceRescue:OutcomeApplyRetryDelays:1"] = "00:00:30",
        }), options);

        options.RetryDelays.Should().Equal(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(30));
        options.OutcomeMargin.Should().Be(TimeSpan.FromSeconds(45));
        options.RescueWindow.Should().Be(TimeSpan.FromMinutes(20));
        options.HangupCauseWait.Should().Be(TimeSpan.FromSeconds(10));
        options.RowSettle.Should().Be(TimeSpan.FromSeconds(1));
        options.OutcomeApplyRetryDelays.Should().Equal(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Bind_ShouldKeepTheDefaults_WhenTheValuesAreEmpty()
    {
        var options = new VoiceRescueOptions();

        VoiceRescueOptionsSetup.Bind(Section(new Dictionary<string, string?>
        {
            ["VoiceRescue:RetryDelays:0"] = "",
            ["VoiceRescue:RetryDelays:1"] = " ",
            ["VoiceRescue:HangupCauseWait"] = "",
            ["VoiceRescue:OutcomeApplyRetryDelays:0"] = "",
        }), options);

        options.RetryDelays.Should().Equal(VoiceRescueOptions.DefaultRetryDelays);
        options.OutcomeApplyRetryDelays.Should().Equal(VoiceRescueOptions.DefaultOutcomeApplyRetryDelays);
        options.HangupCauseWait.Should().Be(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Validator_ShouldAcceptTheDefaults_WhenNothingIsConfigured()
    {
        var result = Validate(new Dictionary<string, string?>());

        result.Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("VoiceRescue:RetryDelays:0", "00:00:29")]
    [InlineData("VoiceRescue:RetryDelays:1", "00:30:01")]
    [InlineData("VoiceRescue:OutcomeMargin", "00:00:00")]
    [InlineData("VoiceRescue:RescueWindow", "00:00:59")]
    [InlineData("VoiceRescue:HangupCauseWait", "00:00:00.999")]
    [InlineData("VoiceRescue:HangupCauseWait", "00:00:11")]
    [InlineData("VoiceRescue:HangupCauseWait", "2")] // a bare number reads as days, so it is refused, not taken as 2 s
    [InlineData("VoiceRescue:RowSettle", "00:00:31")]
    [InlineData("VoiceRescue:OutcomeApplyRetryDelays:0", "00:00:00.499")]
    [InlineData("VoiceRescue:OutcomeApplyRetryDelays:0", "00:00:30.001")]
    [InlineData("VoiceRescue:OutcomeApplyRetryDelays:0", "1")] // 1 day, as for RetryDelays
    public void Validator_ShouldFailNamingTheKey_WhenAValueIsOutOfRange(string key, string value)
    {
        var settings = new Dictionary<string, string?> { [key] = value };
        // An out-of-range element must be reported even when the other one is the default.
        if (key.StartsWith("VoiceRescue:RetryDelays:", StringComparison.Ordinal))
        {
            settings.TryAdd("VoiceRescue:RetryDelays:0", "00:01:00");
            settings.TryAdd("VoiceRescue:RetryDelays:1", "00:05:00");
        }

        var result = Validate(settings);

        result.Failed.Should().BeTrue();
        result.Failures.Should().ContainSingle().Which.Should().Contain(key);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Validator_ShouldFailNamingTheKey_WhenTheDelayCountIsNotTwo(int count)
    {
        var settings = new Dictionary<string, string?>();
        for (var i = 0; i < count; i++)
            settings[$"VoiceRescue:RetryDelays:{i}"] = "00:01:00";

        var result = Validate(settings);

        result.Failed.Should().BeTrue();
        result.Failures.Should().ContainSingle().Which.Should().Contain("VoiceRescue:RetryDelays")
            .And.Contain("exactly 2").And.Contain($"got {count}");
    }

    [Theory]
    [InlineData("VoiceRescue:RetryDelays:1", "5m")]
    [InlineData("VoiceRescue:RowSettle", "five seconds")]
    [InlineData("VoiceRescue:RetryDelays", "00:01:00,00:05:00")]
    [InlineData("VoiceRescue:OutcomeApplyRetryDelays:0", "1s")]
    [InlineData("VoiceRescue:OutcomeApplyRetryDelays", "00:00:01,00:00:03")]
    public void Validator_ShouldFailNamingTheKeyAndValue_WhenAValueIsUnparsable(string key, string value)
    {
        var settings = new Dictionary<string, string?> { [key] = value };
        if (key == "VoiceRescue:RetryDelays:1")
            settings["VoiceRescue:RetryDelays:0"] = "00:01:00";

        var result = Validate(settings);

        result.Failed.Should().BeTrue();
        result.Failures.Should().Contain(f => f.Contains(key, StringComparison.Ordinal)
                                              && f.Contains($"'{value}'", StringComparison.Ordinal),
            "a typo must not silently keep the default");
    }

    [Theory]
    [InlineData(1, "00:00:00.5")]
    [InlineData(3, "00:00:30")]
    public void Validator_ShouldAcceptTheOutcomeApplyDelays_WhenTheCountAndTheValuesAreAtTheirBounds(int count, string value)
    {
        Validate(OutcomeApplyDelays(count, value)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Validator_ShouldFailNamingTheKey_WhenThereAreFourOutcomeApplyDelays()
    {
        var result = Validate(OutcomeApplyDelays(4, "00:00:01"));

        result.Failures.Should().ContainSingle().Which.Should().Contain("VoiceRescue:OutcomeApplyRetryDelays")
            .And.Contain("1 to 3").And.Contain("got 4");
    }

    [Fact]
    public void Validator_ShouldFailNamingTheKey_WhenTheOutcomeApplyDelaysAreEmpty()
    {
        var options = new VoiceRescueOptions { OutcomeApplyRetryDelays = [] };

        var result = new VoiceRescueOptionsValidator(Section(new Dictionary<string, string?>())).Validate(Options.DefaultName, options);

        result.Failures.Should().ContainSingle().Which.Should().Contain("VoiceRescue:OutcomeApplyRetryDelays")
            .And.Contain("1 to 3").And.Contain("got 0");
    }

    [Fact]
    public void Host_ShouldResolveTheDefaults_WhenTheSectionIsAbsent()
    {
        using var factory = Factory(new Dictionary<string, string?>());

        var options = factory.Services.GetRequiredService<IOptions<VoiceRescueOptions>>().Value;

        options.RetryDelays.Should().Equal(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        options.OutcomeMargin.Should().Be(TimeSpan.FromSeconds(30));
        options.RescueWindow.Should().Be(TimeSpan.FromMinutes(10));
        options.HangupCauseWait.Should().Be(TimeSpan.FromSeconds(2));
        options.RowSettle.Should().Be(TimeSpan.FromSeconds(5));
        options.OutcomeApplyRetryDelays.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Host_ShouldResolveTheBoundValues_WhenTheSectionSetsThem()
    {
        using var factory = Factory(new Dictionary<string, string?>
        {
            ["VoiceRescue:RetryDelays:0"] = "00:02:00",
            ["VoiceRescue:RetryDelays:1"] = "00:10:00",
            ["VoiceRescue:HangupCauseWait"] = "00:00:03",
        });

        var options = factory.Services.GetRequiredService<IOptions<VoiceRescueOptions>>().Value;

        options.RetryDelays.Should().Equal(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10));
        options.HangupCauseWait.Should().Be(TimeSpan.FromSeconds(3));
        options.RowSettle.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("VoiceRescue:HangupCauseWait", "00:00:30")]
    [InlineData("VoiceRescue:RetryDelays:0", "00:00:10")]
    [InlineData("VoiceRescue:OutcomeApplyRetryDelays:0", "00:00:31")]
    public void Host_ShouldFailStartupNamingTheKey_WhenAValueIsOutOfRange(string key, string value)
    {
        using var factory = Factory(new Dictionary<string, string?>
        {
            ["VoiceRescue:RetryDelays:0"] = "00:01:00",
            ["VoiceRescue:RetryDelays:1"] = "00:05:00",
            [key] = value,
        });

        var start = () => factory.Services;

        start.Should().Throw<Exception>()
            .Where(e => Flatten(e).Contains(key, StringComparison.Ordinal),
                "the startup failure names the key so the deployer knows what to fix");
    }

    private static Dictionary<string, string?> OutcomeApplyDelays(int count, string value) =>
        Enumerable.Range(0, count).ToDictionary(i => $"VoiceRescue:OutcomeApplyRetryDelays:{i}", string? (_) => value);

    private static IConfiguration Section(IReadOnlyDictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection(VoiceRescueOptionsSetup.SectionName);

    private static ValidateOptionsResult Validate(IReadOnlyDictionary<string, string?> settings)
    {
        var section = Section(settings);
        var options = new VoiceRescueOptions();
        VoiceRescueOptionsSetup.Bind(section, options);
        return new VoiceRescueOptionsValidator(section).Validate(Options.DefaultName, options);
    }

    // EntryPointStartPlatformApiFactory, not PlatformApiFactory: a failed start must surface its own exception, which
    // the factory's deferred start loses to an ObjectDisposedException on a loaded runner.
    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory(
        IReadOnlyDictionary<string, string?> settings) =>
        new EntryPointStartPlatformApiFactory().WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
                builder.UseSetting(key, value);
        });

    private static string Flatten(Exception e)
    {
        var text = new System.Text.StringBuilder();
        for (Exception? current = e; current is not null; current = current.InnerException)
            text.AppendLine(current.Message);
        if (e is AggregateException aggregate)
            foreach (var inner in aggregate.InnerExceptions)
                text.AppendLine(Flatten(inner));
        return text.ToString();
    }
}
