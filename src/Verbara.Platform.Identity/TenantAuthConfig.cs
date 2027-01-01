namespace Verbara.Platform.Identity;

public sealed class TenantAuthConfig
{
    public required string TenantId { get; init; }
    public string MfaPolicy { get; set; } = "optional";
    public IReadOnlyList<string> MfaRequiredRoles { get; set; } = [];
    public int PasswordMinLength { get; set; } = 12;
    public bool PasswordRequireUppercase { get; set; } = true;
    public bool PasswordRequireNumber { get; set; } = true;
    public bool PasswordRequireSpecial { get; set; }
    public int LockoutThreshold { get; set; } = 5;
    public int LockoutDurationMinutes { get; set; } = 15;
    public int SessionIdleTimeoutMinutes { get; set; } = 30;
    public int SessionAbsoluteTimeoutHours { get; set; } = 12;
    public bool OidcEnabled { get; set; }
    public string? OidcAuthority { get; set; }
    public string? OidcClientId { get; set; }
    public string? OidcClientSecret { get; set; }
    public bool OidcAutoCreateUsers { get; set; } = true;
    public string OidcDefaultRole { get; set; } = "Agent";

    /// <summary>
    /// Whether an ID token with no <c>email_verified</c> claim is enough to link an existing account that has the
    /// token's address (Platform/ADR-0056). Default <see langword="false"/>. It never excuses a claim that is present
    /// and not true. It is a statement about the provider at <see cref="OidcAuthority"/>, so the settings routes turn
    /// it off when that address changes.
    /// </summary>
    public bool OidcTrustEmailWithoutVerifiedClaim { get; set; }

    /// <summary>
    /// R5.2 PB.2 / C.7 — maximum number of concurrent impersonation sessions
    /// allowed for actors operating against this tenant. Default 3 protects
    /// against an admin token leak fanning out into many shadow tokens.
    /// </summary>
    public int ImpersonationMaxConcurrentSessions { get; set; } = 3;

    /// <summary>
    /// R5.2 PB.2 / C.7 — auto-timeout (minutes) after which an active
    /// impersonation session is forcibly revoked by the
    /// <c>ImpersonationSessionTimeoutService</c> sweep. Default 240 (4 hours)
    /// matches the audit-control window most enterprise SOC2 reviewers expect.
    /// </summary>
    public int ImpersonationAutoTimeoutMinutes { get; set; } = 240;

    /// <summary>
    /// W3 — Redis presence-key TTL (seconds) for server-side agent liveness.
    /// The liveness reaper forces a routable agent Offline when its presence
    /// key is missing. The client heartbeats well within this window
    /// (~20 s &lt;&lt; 60 s). <c>&lt;= 0</c> disables liveness reaping for the tenant.
    /// </summary>
    public int AgentLivenessTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// W4 — max minutes a deferred ("pause-when-free") request may stay pending before
    /// the drain sweep force-applies it + raises a supervisor alert. Default 30.
    /// <c>&lt;= 0</c> disables the timeout (the pending waits indefinitely for active work to drain).
    /// </summary>
    public int PendingPauseTimeoutMinutes { get; set; } = 30;

    /// <summary>
    /// W5 — seconds the owner agent must remain Offline before the work-failover sweep
    /// re-queues their orphaned digital conversations. Default 30. <c>&lt;= 0</c> disables
    /// failover re-queueing for the tenant.
    /// </summary>
    public int WorkFailoverGraceSeconds { get; set; } = 30;

    /// <summary>
    /// Per-tenant grace (seconds) a dropped voice caller waits before a rescue callback is
    /// originated, measured from the call's WrapUp. Default 25. 0 (or less) disables voice
    /// callback-rescue for the tenant. (W5b)
    /// Column <c>tenant_auth_config.voice_callback_grace_seconds</c>, <b>set by SQL only</b>
    /// (rescue-callback-follows-the-dial-outcome, design D5): both stores read it in <c>GetAsync</c> and <b>neither</b>
    /// writes it in <c>SaveAsync</c>, so the whole-row save of a cached, pre-UPDATE row cannot undo the documented off
    /// switch. A new row gets the column default. No endpoint, DTO field or Web field exposes it.
    /// </summary>
    public int VoiceCallbackGraceSeconds { get; set; } = 25;

    /// <summary>
    /// rescue-callback-follows-the-dial-outcome (design D5): how many times the voice callback rescue calls a dropped
    /// caller back after a failed call (busy, no answer, congestion); calls = 1 + this value, 0 sends the first failure
    /// to the supervisor. Range 0..2, default 2. Column <c>tenant_auth_config.voice_callback_max_retries</c>
    /// (migration 040, <c>CHECK</c> 0..2), <b>set by SQL only</b>: both stores read it in <c>GetAsync</c> and
    /// <b>neither</b> writes it in <c>SaveAsync</c>. No endpoint, DTO field or Web field exposes it.
    /// </summary>
    public int VoiceCallbackMaxRetries { get; set; } = 2;

    /// <summary>
    /// W6 per-tenant default channel capacity; agents inherit unless overridden
    /// (sparse per-agent <c>ChannelCapacityOverride</c> wins field-by-field at read time).
    /// </summary>
    public int MaxVoiceDefault { get; set; } = 1;

    /// <inheritdoc cref="MaxVoiceDefault"/>
    public int MaxChatDefault { get; set; } = 3;

    /// <inheritdoc cref="MaxVoiceDefault"/>
    public int MaxEmailDefault { get; set; } = 5;

    /// <inheritdoc cref="MaxVoiceDefault"/>
    public int MaxSmsDefault { get; set; } = 3;

    /// <inheritdoc cref="MaxVoiceDefault"/>
    public int MaxTotalDefault { get; set; } = 5;

    /// <summary>
    /// v1.3.0 IP Allowlist — when true, requests from IPs not matching any
    /// row in tenant_ip_allowlist are rejected with 403. When false, the
    /// allowlist is dormant regardless of the entries that may exist.
    /// Cannot be flipped to true while the entry list is empty.
    /// See docs/specs/2026-05-02-ip-allowlist-design.md §4.
    /// </summary>
    public bool IpAllowlistEnabled { get; set; }

    /// <summary>
    /// conversations-close-after-inactivity (design D11): the tenant's override of the host inactivity window
    /// (<c>Conversations:InactivityCloseAfterHours</c>), in hours; <see langword="null"/> means the host default.
    /// Column <c>tenant_auth_config.inactivity_close_after_hours</c>, set by SQL only: both stores read it in
    /// <c>GetAsync</c> and <b>neither</b> writes it in <c>SaveAsync</c> — the whole-row save of a cached, pre-UPDATE
    /// row must not write a stale value over the SQL-set one. No endpoint, DTO field or Web field exposes it.
    /// </summary>
    public int? InactivityCloseAfterHours { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>
    /// A separate object with the same values, for a caller that changes the row before it saves it: a store may
    /// return the instance it caches, and a request that is refused must leave that one as it was.
    /// </summary>
    public TenantAuthConfig Copy() => (TenantAuthConfig)MemberwiseClone();

    public bool IsMfaRequiredForRole(string role) =>
        MfaPolicy switch
        {
            "required_all" => true,
            "required_for_roles" => MfaRequiredRoles.Contains(role, StringComparer.OrdinalIgnoreCase),
            _ => false,
        };
}
