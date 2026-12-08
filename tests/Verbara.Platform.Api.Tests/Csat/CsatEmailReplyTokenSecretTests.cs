using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Verbara.Platform.Api.Services;
using Verbara.Sdk.Pro.CsatRunner.Options;
using Verbara.Sdk.Pro.CsatRunner.Tokens;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// Spec csat "CSAT email reply token secret" (csat-email-reply-secret-is-required, design D-signer): the email reply
/// token is signed only with <c>Csat:Email:TokenSigningSecret</c> of at least 32 bytes, read at first use; while it is
/// unset, empty or shorter, it is not usable and one warning per process names the setting.
/// </summary>
public sealed class CsatEmailReplyTokenSecretTests
{
    private const string Setting = "Csat:Email:TokenSigningSecret";
    private const string Secret32 = "csat-email-secret-0123456789abcd"; // 32 bytes
    private const string Secret31 = "csat-email-secret-0123456789abc"; // 31 bytes

    [Fact]
    public void IsUsable_ShouldBeFalseAndWarnOnceNamingTheSetting_WhenSecretIsUnset()
    {
        var logger = new CapturingLogger();
        var secret = new CsatEmailReplyTokenSecret(Config(null), logger);

        secret.IsUsable.Should().BeFalse();
        secret.IsUsable.Should().BeFalse();

        logger.Warnings.Should().ContainSingle()
            .Which.Should().Contain(Setting).And.Contain("is not set").And.Contain("Csat:WebChatTokenSecret");
    }

    [Fact]
    public void IsUsable_ShouldBeFalseAndWarnOnce_WhenSecretIsEmpty()
    {
        var logger = new CapturingLogger();
        var secret = new CsatEmailReplyTokenSecret(Config(string.Empty), logger);

        secret.IsUsable.Should().BeFalse();
        secret.Value.Should().BeNull();
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(Setting).And.Contain("is not set");
    }

    [Fact]
    public void IsUsable_ShouldBeFalseAndSayShorterThan32Bytes_WhenSecretIs31Bytes()
    {
        var logger = new CapturingLogger();
        var secret = new CsatEmailReplyTokenSecret(Config(Secret31), logger);

        secret.IsUsable.Should().BeFalse();
        secret.Value.Should().BeNull();
        logger.Warnings.Should().ContainSingle()
            .Which.Should().Contain(Setting).And.Contain("shorter than 32 bytes").And.NotContain(Secret31);
    }

    [Fact]
    public void IsUsable_ShouldBeTrueWithNoWarning_WhenSecretIs32Bytes()
    {
        var logger = new CapturingLogger();
        var secret = new CsatEmailReplyTokenSecret(Config(Secret32), logger);

        secret.IsUsable.Should().BeTrue();
        secret.Value.Should().Be(Secret32);
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Constructor_ShouldNotReadTheSetting_WhenNothingAsksForIt()
    {
        using var configuration = new GatedConfiguration(null);
        var logger = new CapturingLogger();

        _ = new CsatEmailReplyTokenSecret(configuration, logger);

        configuration.Reads.Should().Be(0);
        logger.Warnings.Should().BeEmpty();
    }

    /// <summary>
    /// Eight callers meet on a barrier before the holder and read <c>IsUsable</c> together. The holder's first
    /// resolution is the race point: a holder that lets more than one thread into it logs more than one warning.
    /// </summary>
    [Fact]
    public async Task IsUsable_ShouldWarnExactlyOnce_WhenEightCallersReadItConcurrentlyFirst()
    {
        const int callers = 8;
        var bound = TimeSpan.FromSeconds(5);
        using var configuration = new GatedConfiguration(null);
        var logger = new CapturingLogger();
        var secret = new CsatEmailReplyTokenSecret(configuration, logger);
        using var barrier = new Barrier(callers);

        // Dedicated threads: a starved thread pool would start the callers too late to meet on the barrier.
        var readers = Enumerable.Range(0, callers).Select(_ => Task.Factory.StartNew(() =>
        {
            if (!barrier.SignalAndWait(bound))
                throw new TimeoutException("the callers did not meet on the barrier within 5 s");
            return secret.IsUsable;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        configuration.ReleaseAfterBarrier(barrier, bound);

        var usable = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(15));

        usable.Should().OnlyContain(u => !u);
        logger.Warnings.Should().ContainSingle("exactly one warning per process after concurrent first reads");
    }

    private static IConfiguration Config(string? value) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : [new KeyValuePair<string, string?>(Setting, value)])
            .Build();

    /// <summary>A configuration stub over one value that counts its reads.</summary>
    private sealed class GatedConfiguration(string? value) : IConfiguration, IDisposable
    {
        private readonly ManualResetEventSlim _release = new(initialState: true);
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public string? this[string key]
        {
            get
            {
                Interlocked.Increment(ref _reads);
                // widen: wait for the release here
                return string.Equals(key, Setting, StringComparison.Ordinal) ? value : null;
            }
            set => throw new NotSupportedException();
        }

        /// <summary>The widened window's release; without the widen patch the stub never waits.</summary>
        public void ReleaseAfterBarrier(Barrier barrier, TimeSpan bound)
        {
            _ = barrier;
            _ = bound;
            _release.Set();
        }

        public void Dispose() => _release.Dispose();

        public IEnumerable<IConfigurationSection> GetChildren() => [];

        public IChangeToken GetReloadToken() => throw new NotSupportedException();

        public IConfigurationSection GetSection(string key) => throw new NotSupportedException();
    }

    internal sealed class CapturingLogger : ILogger<CsatEmailReplyTokenSecret>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _warnings = new();

        public IReadOnlyList<string> Warnings => [.. _warnings];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                _warnings.Enqueue(formatter(state, exception));
        }
    }
}

/// <summary>
/// Design D-signer: the deferred signer builds Pro's <see cref="HmacCsatReplyTokenSigner"/> from
/// <c>Csat:Email:TokenSigningSecret</c> at first use, and refuses to sign while the secret is not usable.
/// </summary>
public sealed class DeferredCsatEmailReplyTokenSignerTests
{
    private const string Setting = "Csat:Email:TokenSigningSecret";
    private const string Secret44 = "Zm9vYmFyLWNzYXQtZW1haWwtcmVwbHktc2VjcmV0LTQ0"; // 44 bytes

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("csat-email-secret-0123456789abc")]
    public void Sign_ShouldThrowNamingTheSetting_WhenSecretIsNotUsable(string? value)
    {
        var signer = Signer(value);

        var sign = () => signer.Sign("ten-1", "conv-1", "resp-1", DateTimeOffset.UtcNow);

        sign.Should().Throw<InvalidOperationException>().WithMessage($"*{Setting}*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("csat-email-secret-0123456789abc")]
    public void Verify_ShouldReturnNull_WhenSecretIsNotUsable(string? value)
    {
        var other = new HmacCsatReplyTokenSigner(Secret44, TimeSpan.FromDays(7));
        var now = DateTimeOffset.UtcNow;
        var token = other.Sign("ten-1", "conv-1", "resp-1", now);

        Signer(value).Verify(token, now).Should().BeNull();
    }

    [Fact]
    public void Sign_ShouldProduceATokenProsSignerAccepts_WhenSecretIsUsable()
    {
        var now = DateTimeOffset.UtcNow;
        var token = Signer(Secret44).Sign("ten-1", "conv-1", "resp-1", now);

        // The mail service checks replies with Pro's signer over the same value and its 7-day TTL.
        var verified = new HmacCsatReplyTokenSigner(Secret44, TimeSpan.FromDays(7)).Verify(token, now.AddDays(6));

        verified.Should().NotBeNull();
        verified!.TenantId.Should().Be("ten-1");
        verified.ConversationId.Should().Be("conv-1");
        verified.SurveyResponseId.Should().Be("resp-1");
        Signer(Secret44).Verify(token, now)!.SurveyResponseId.Should().Be("resp-1");
    }

    private static DeferredCsatEmailReplyTokenSigner Signer(string? value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : [new KeyValuePair<string, string?>(Setting, value)])
            .Build();
        return new DeferredCsatEmailReplyTokenSigner(
            new CsatEmailReplyTokenSecret(configuration, new CsatEmailReplyTokenSecretTests.CapturingLogger()),
            new CsatRunnerOptions());
    }
}
