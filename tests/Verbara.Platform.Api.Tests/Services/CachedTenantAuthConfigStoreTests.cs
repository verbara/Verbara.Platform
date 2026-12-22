using Verbara.Platform.Api.Services;
using Verbara.Platform.Identity;
using Verbara.Platform.Storage.InMemory;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Verbara.Platform.Api.Tests.Services;

/// <summary>
/// AHH Phase 1 — IMemoryCache decorator over <see cref="ITenantAuthConfigStore"/>.
/// </summary>
public sealed class CachedTenantAuthConfigStoreTests : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    [Fact]
    public async Task GetAsync_ShouldReturnCachedValue_WhenCacheIsWarm()
    {
        var inner = Substitute.For<ITenantAuthConfigStore>();
        inner.GetAsync("t1", Arg.Any<CancellationToken>()).Returns(MakeConfig("t1"));
        var sut = new CachedTenantAuthConfigStore(inner, _cache);

        var first = await sut.GetAsync("t1", CancellationToken.None);
        var second = await sut.GetAsync("t1", CancellationToken.None);

        first.Should().NotBeNull();
        second.Should().Be(first);
        await inner.Received(1).GetAsync("t1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAsync_ShouldCacheNullResult_WhenInnerReturnsNull()
    {
        var inner = Substitute.For<ITenantAuthConfigStore>();
        inner.GetAsync("missing", Arg.Any<CancellationToken>()).Returns((TenantAuthConfig?)null);
        var sut = new CachedTenantAuthConfigStore(inner, _cache);

        await sut.GetAsync("missing", CancellationToken.None);
        await sut.GetAsync("missing", CancellationToken.None);

        // Null caching prevents thundering-herd of DB reads for unconfigured tenants.
        await inner.Received(1).GetAsync("missing", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SaveAsync_ShouldInvalidateCache_WhenWriteCompletes()
    {
        var inner = Substitute.For<ITenantAuthConfigStore>();
        inner.GetAsync("t1", Arg.Any<CancellationToken>())
            .Returns(MakeConfig("t1"), MakeConfig("t1", lockout: 15));
        var sut = new CachedTenantAuthConfigStore(inner, _cache);

        var initial = await sut.GetAsync("t1", CancellationToken.None);
        initial!.LockoutDurationMinutes.Should().Be(10);

        await sut.SaveAsync(MakeConfig("t1", lockout: 15), CancellationToken.None);

        var afterSave = await sut.GetAsync("t1", CancellationToken.None);
        afterSave!.LockoutDurationMinutes.Should().Be(15);
        await inner.Received(2).GetAsync("t1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAsync_ShouldRespectTtl_WhenItemExpires()
    {
        var fakeTimeProvider = new FakeTimeProvider();
        // Drive the MemoryCache's expiry scanning off the same fake time source so advancing
        // virtual time evicts the entry deterministically — no wall-clock sleep.
        using var clockedCache = new MemoryCache(new MemoryCacheOptions
        {
            Clock = new FakeTimeProviderSystemClock(fakeTimeProvider),
        });
        var inner = Substitute.For<ITenantAuthConfigStore>();
        inner.GetAsync("t1", Arg.Any<CancellationToken>())
            .Returns(MakeConfig("t1"), MakeConfig("t1"));
        var sut = new CachedTenantAuthConfigStore(inner, clockedCache, ttl: TimeSpan.FromMilliseconds(50));

        await sut.GetAsync("t1", CancellationToken.None);
        fakeTimeProvider.Advance(TimeSpan.FromMilliseconds(120));
        await sut.GetAsync("t1", CancellationToken.None);

        // The 2nd inner hit proves the 50ms TTL entry was actually evicted after advancing time.
        await inner.Received(2).GetAsync("t1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateTenantAuth_ShouldClearCachedEntry_WhenSinkInterfaceCalled()
    {
        var inner = Substitute.For<ITenantAuthConfigStore>();
        inner.GetAsync("t1", Arg.Any<CancellationToken>()).Returns(MakeConfig("t1"));
        var sut = new CachedTenantAuthConfigStore(inner, _cache);

        // Warm
        _ = await sut.GetAsync("t1", CancellationToken.None);
        // Sink-interface invalidation (Redis pubsub fan-in path)
        sut.InvalidateTenantAuth("t1");
        // Next read must hit the inner store again
        _ = await sut.GetAsync("t1", CancellationToken.None);

        await inner.Received(2).GetAsync("t1", Arg.Any<CancellationToken>());
    }

    // rescue-callback-follows-the-dial-outcome task 1.3 (design D5): the two voice-rescue columns are set by SQL only.
    // An operator's UPDATE invalidates nothing, so an unrelated settings save (the AuthAdminEndpoints path) loads the
    // cached, pre-UPDATE entity and saves it whole; the stored rescue values must survive it.

    [Fact]
    public async Task SaveAsync_ShouldKeepTheSqlSetRescueValues_WhenAnUnrelatedSaveWritesTheCachedEntity()
    {
        var inner = new InMemoryTenantAuthConfigStore();
        await inner.SaveAsync(new TenantAuthConfig { TenantId = "t1" }, CancellationToken.None);
        var sut = new CachedTenantAuthConfigStore(inner, _cache);

        var cached = await sut.GetAsync("t1", CancellationToken.None);
        cached!.VoiceCallbackMaxRetries.Should().Be(2);
        cached.VoiceCallbackGraceSeconds.Should().Be(25);

        inner.SeedVoiceCallbackMaxRetries("t1", 0); // the SQL UPDATE: invalidates nothing
        inner.SeedVoiceCallbackGraceSeconds("t1", 0);

        var loaded = await sut.GetAsync("t1", CancellationToken.None);
        // The in-memory store hands out its own instance, so the seed reached it; a Postgres read materializes a new
        // entity per read. Put back what the cached pre-UPDATE row carried before the unrelated save writes it whole.
        loaded!.VoiceCallbackMaxRetries = 2;
        loaded.VoiceCallbackGraceSeconds = 25;
        loaded.LockoutThreshold = 7;
        await sut.SaveAsync(loaded, CancellationToken.None);

        var stored = await inner.GetAsync("t1", CancellationToken.None);
        stored!.VoiceCallbackMaxRetries.Should().Be(0, "the whole-row save never writes the retries (D5)");
        stored.VoiceCallbackGraceSeconds.Should().Be(0, "the whole-row save never writes the grace (D5)");
        stored.LockoutThreshold.Should().Be(7, "the unrelated field changed");
    }

    public void Dispose() => _cache.Dispose();

    /// <summary>
    /// Adapts the modern <see cref="TimeProvider"/> to the legacy
    /// <see cref="ISystemClock"/> that <see cref="MemoryCacheOptions.Clock"/> consumes,
    /// so a single <see cref="FakeTimeProvider"/> drives MemoryCache expiry scanning.
    /// </summary>
    private sealed class FakeTimeProviderSystemClock : ISystemClock
    {
        private readonly TimeProvider _timeProvider;

        public FakeTimeProviderSystemClock(TimeProvider timeProvider) => _timeProvider = timeProvider;

        public DateTimeOffset UtcNow => _timeProvider.GetUtcNow();
    }

    private static TenantAuthConfig MakeConfig(string tenantId, int lockout = 10) => new()
    {
        TenantId = tenantId,
        MfaPolicy = "optional",
        MfaRequiredRoles = [],
        PasswordMinLength = 12,
        PasswordRequireUppercase = true,
        PasswordRequireNumber = true,
        PasswordRequireSpecial = true,
        LockoutThreshold = 5,
        LockoutDurationMinutes = lockout,
        SessionIdleTimeoutMinutes = 30,
        SessionAbsoluteTimeoutHours = 12,
        OidcEnabled = false,
        OidcAutoCreateUsers = false,
        OidcDefaultRole = "Agent",
        ImpersonationMaxConcurrentSessions = 3,
        ImpersonationAutoTimeoutMinutes = 240,
    };
}
