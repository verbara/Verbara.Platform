using System.Collections.Concurrent;
using Verbara.Platform.Identity;

namespace Verbara.Platform.Storage.InMemory;

internal sealed class InMemoryTenantAuthConfigStore : ITenantAuthConfigStore
{
    private const int DefaultVoiceCallbackGraceSeconds = 25;
    private const int DefaultVoiceCallbackMaxRetries = 2;

    private readonly ConcurrentDictionary<string, TenantAuthConfig> _items = new();

    // conversations-close-after-inactivity (design D11): the per-tenant inactivity window override, kept apart from
    // the saved entities as the Postgres column is kept out of the upsert: GetAsync reads it, SaveAsync never writes it.
    private readonly ConcurrentDictionary<string, int?> _inactivityOverrides = new();

    // rescue-callback-follows-the-dial-outcome (design D5): the two SQL-only voice-rescue columns, kept apart the same
    // way. A tenant with no stored value reads the column default (25 s, 2 retries).
    private readonly ConcurrentDictionary<string, int> _voiceCallbackGrace = new();
    private readonly ConcurrentDictionary<string, int> _voiceCallbackMaxRetries = new();

    public Task<TenantAuthConfig?> GetAsync(string tenantId, CancellationToken ct)
    {
        if (_items.TryGetValue(tenantId, out var config))
            ApplySqlOnlyColumns(config);
        return Task.FromResult(config);
    }

    public Task SaveAsync(TenantAuthConfig config, CancellationToken ct)
    {
        ApplySqlOnlyColumns(config);
        _items[config.TenantId] = config;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Sets the tenant's inactivity window override the way an operator's SQL <c>UPDATE</c> does (test seam; design
    /// D11). The tenant's row is created first when it has none.
    /// </summary>
    internal void SeedInactivityCloseAfterHours(string tenantId, int? hours)
    {
        _inactivityOverrides[tenantId] = hours;
        _items.GetOrAdd(tenantId, id => new TenantAuthConfig { TenantId = id }).InactivityCloseAfterHours = hours;
    }

    /// <summary>
    /// Sets the tenant's voice-rescue grace the way an operator's SQL <c>UPDATE</c> does (test seam;
    /// rescue-callback-follows-the-dial-outcome design D5). The tenant's row is created first when it has none.
    /// </summary>
    internal void SeedVoiceCallbackGraceSeconds(string tenantId, int seconds)
    {
        _voiceCallbackGrace[tenantId] = seconds;
        _items.GetOrAdd(tenantId, id => new TenantAuthConfig { TenantId = id }).VoiceCallbackGraceSeconds = seconds;
    }

    /// <summary>
    /// Sets the tenant's voice-rescue retries the way an operator's SQL <c>UPDATE</c> does (test seam;
    /// rescue-callback-follows-the-dial-outcome design D5). The tenant's row is created first when it has none. Unlike
    /// the column's <c>CHECK</c>, the seam does not refuse a value outside 0..2.
    /// </summary>
    internal void SeedVoiceCallbackMaxRetries(string tenantId, int retries)
    {
        _voiceCallbackMaxRetries[tenantId] = retries;
        _items.GetOrAdd(tenantId, id => new TenantAuthConfig { TenantId = id }).VoiceCallbackMaxRetries = retries;
    }

    private void ApplySqlOnlyColumns(TenantAuthConfig config)
    {
        var tenantId = config.TenantId;
        config.InactivityCloseAfterHours = _inactivityOverrides.TryGetValue(tenantId, out var hours) ? hours : null;
        config.VoiceCallbackGraceSeconds = _voiceCallbackGrace.TryGetValue(tenantId, out var grace)
            ? grace
            : DefaultVoiceCallbackGraceSeconds;
        config.VoiceCallbackMaxRetries = _voiceCallbackMaxRetries.TryGetValue(tenantId, out var retries)
            ? retries
            : DefaultVoiceCallbackMaxRetries;
    }
}
