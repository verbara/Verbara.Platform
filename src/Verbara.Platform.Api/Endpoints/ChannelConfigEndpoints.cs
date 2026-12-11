using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Platform.Audit;
using Verbara.Platform.Channels.Core;
using Verbara.Platform.Core;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Verbara.Platform.Api.Serialization;

namespace Verbara.Platform.Api.Endpoints;

internal static class ChannelConfigEndpoints
{
    public static void MapChannelConfigEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/channels").RequireAuthorization("AdminOnly").RequireOperationalTenant();

        group.MapGet("/", ListChannelConfigs);
        group.MapGet("/{channel}", GetChannelConfig);
        group.MapPut("/{channel}", UpdateChannelConfig)
            .WithSummary("Update a channel's configuration")
            .WithDescription(
                "Merges with what is stored, key by key: an omitted or blank key keeps its value, a value replaces it, `null` " +
                "removes it. A key outside the channel's schema answers 400 `unknown-credential-key`. On WebChat, a new " +
                "`identityTokenSecret` (32 to 512 characters, else 400 `weak-identity-token-secret`) moves the old one to " +
                "`identityTokenSecretPrevious`, which verifies for 24 hours from `identityTokenSecretReplacedAt`. " +
                "`identityTokenSecretPrevious` accepts only `null`, which ends that time at once, and " +
                "`identityTokenSecretReplacedAt` cannot be named at all: both answer 400 `server-managed-credential-key` otherwise.");
        group.MapPost("/{channel}/test", TestChannelConfig);

        // agent-console-contract-debt (C7): the gate of POST /conversations, so anyone who may start can see what on.
        var channels = app.MapGroup("/channels").RequireAuthorization("Authenticated").RequireOperationalTenant();

        channels.MapGet("/available", ListAvailableChannels);
    }

    /// <summary><c>400</c> code: a key outside the channel's declared credential schema.</summary>
    internal const string UnknownCredentialKeyCode = "unknown-credential-key";

    /// <summary><c>400</c> code: a value for a key only the server writes.</summary>
    internal const string ServerManagedCredentialKeyCode = "server-managed-credential-key";

    /// <summary><c>400</c> code: a WebChat identity token secret outside the allowed length.</summary>
    internal const string WeakIdentityTokenSecretCode = "weak-identity-token-secret";

    /// <summary><c>400</c> code: the route names no known channel.</summary>
    internal const string InvalidChannelCode = "invalid-channel";

    // The channels the host has a connector for and the tenant has active, in ChannelType order. This is what the
    // console offers, not a check on a start: POST /conversations decides on the registry alone.
    private static async Task<Ok<AvailableChannelDto[]>> ListAvailableChannels(
        HttpContext context,
        [FromServices] IChannelRegistry registry,
        [FromServices] ITenantChannelConfigStore store,
        CancellationToken ct)
    {
        var tenantId = GetTenantId(context);
        var available = new List<AvailableChannelDto>();

        foreach (var channel in registry.AvailableChannels.OrderBy(channel => (int)channel))
        {
            var config = await store.GetAsync(tenantId, channel, ct);
            if (config is { IsActive: true })
                available.Add(new AvailableChannelDto(channel));
        }

        return TypedResults.Ok(available.ToArray());
    }

    private static async Task<Ok<ChannelConfigResponse[]>> ListChannelConfigs(
        HttpContext context,
        [FromServices] ITenantChannelConfigStore store,
        CancellationToken ct)
    {
        var tenantId = GetTenantId(context);
        var results = new List<ChannelConfigResponse>();

        foreach (var channelType in Enum.GetValues<ChannelType>())
            results.Add(ToResponse(channelType, await store.GetAsync(tenantId, channelType, ct)));

        return TypedResults.Ok(results.ToArray());
    }

    private static async Task<Results<Ok<ChannelConfigResponse>, BadRequest<ErrorDetailResponse>>> GetChannelConfig(
        string channel,
        HttpContext context,
        [FromServices] ITenantChannelConfigStore store,
        CancellationToken ct)
    {
        if (!Enum.TryParse<ChannelType>(channel, ignoreCase: true, out var channelType))
            return TypedResults.BadRequest(new ErrorDetailResponse(InvalidChannelCode, []));

        var tenantId = GetTenantId(context);
        return TypedResults.Ok(ToResponse(channelType, await store.GetAsync(tenantId, channelType, ct)));
    }

    // whatsapp-works-for-real D15: the request merges into what is stored (omitted or blank keeps, value
    // replaces, null removes); the response and the audit record carry key names, never a value.
    private static async Task<Results<Ok<ChannelConfigResponse>, BadRequest<ErrorDetailResponse>>> UpdateChannelConfig(
        string channel,
        HttpContext context,
        [FromBody] UpdateChannelConfigRequest body,
        [FromServices] ITenantChannelConfigStore store,
        [FromServices] IAuditService audit,
        [FromServices] TimeProvider clock,
        CancellationToken ct)
    {
        if (!Enum.TryParse<ChannelType>(channel, ignoreCase: true, out var channelType))
            return TypedResults.BadRequest(new ErrorDetailResponse(InvalidChannelCode, []));

        var unknownKeys = ChannelCredentialMerge.UnknownKeys(channelType, body.Credentials);
        if (unknownKeys.Count > 0)
            return TypedResults.BadRequest(new ErrorDetailResponse(UnknownCredentialKeyCode, unknownKeys));

        var serverManagedKeys = ChannelCredentialMerge.ServerManagedKeys(channelType, body.Credentials);
        if (serverManagedKeys.Count > 0)
            return TypedResults.BadRequest(new ErrorDetailResponse(ServerManagedCredentialKeyCode, serverManagedKeys));

        var weakKeys = ChannelCredentialMerge.WeakSecretKeys(channelType, body.Credentials);
        if (weakKeys.Count > 0)
            return TypedResults.BadRequest(new ErrorDetailResponse(WeakIdentityTokenSecretCode, weakKeys));

        var tenantId = GetTenantId(context);
        var before = await store.GetAsync(tenantId, channelType, ct);
        var merge = ChannelCredentialMerge.Apply(channelType, before?.Credentials, body.Credentials, clock.GetUtcNow());
        var config = new TenantChannelConfig
        {
            TenantId = tenantId,
            Channel = channelType,
            IsActive = body.IsActive,
            Credentials = merge.Credentials,
        };
        await store.SaveAsync(config, ct);
        await audit.RecordAsync(
            tenantId, category: "config", action: "channel.configured", severity: "info",
            actorId: context.User.FindFirst("sub")?.Value ?? "system", actorType: "user",
            targetId: channel, targetType: "channel",
            // ADR-0026 Phase A.2 — anonymous types `new { ... }` cannot be
            // serialized under AOT with reflection disabled. Use a typed DTO
            // that's registered in ApiJsonContext.
            changes: AuditChanges.Of(
                before: before is null ? null : new ChannelChangeAudit(before.Channel.ToString(), before.IsActive),
                after: new ChannelChangeAudit(config.Channel.ToString(), config.IsActive), ApiJsonContext.Default.ChannelChangeAudit),
            metadata: new Dictionary<string, string>
            {
                ["ip"] = context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                ["endpoint"] = context.Request.Path.Value ?? "",
                // Names only (D15): which keys were replaced or removed, never a value.
                ["changed_keys"] = string.Join(',', merge.ChangedKeys),
            },
            ct: ct);
        return TypedResults.Ok(ToResponse(channelType, config));
    }

    /// <summary>
    /// The redacted view of a channel's configuration: every canonical key of a declared schema (isSet false
    /// when absent or blank) followed by any stored key outside it, so a legacy key can be seen and removed;
    /// or the stored keys of a channel without a schema — never a value.
    /// </summary>
    internal static ChannelConfigResponse ToResponse(ChannelType channel, TenantChannelConfig? config)
    {
        var stored = config?.Credentials;
        var storedKeys = (stored?.Keys ?? []).Order(StringComparer.Ordinal);
        var keys = ChannelCredentialSchemas.For(channel) is { } schema
            ? schema.Keys.Select(k => k.Name).Concat(storedKeys.Where(k => !schema.Contains(k)))
            : storedKeys;

        var credentials = keys
            .Select(key => new ChannelCredentialStatus(
                key,
                stored is not null && stored.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)))
            .ToArray();

        return new ChannelConfigResponse(channel.ToString(), config?.IsActive ?? false, config is not null, credentials);
    }

    // whatsapp-works-for-real D15: a real provider call where the channel module registered a tester
    // (WhatsApp: the Graph API with the tenant's own token); every other channel is not-testable and never
    // reports success. The outcome is the body; 200 means the test ran, not that it passed.
    private static async Task<Results<Ok<ChannelTestResponse>, BadRequest<ErrorDetailResponse>>> TestChannelConfig(
        string channel,
        HttpContext context,
        [FromServices] IEnumerable<IChannelConnectionTester> testers,
        CancellationToken ct)
    {
        if (!Enum.TryParse<ChannelType>(channel, ignoreCase: true, out var channelType))
            return TypedResults.BadRequest(new ErrorDetailResponse(InvalidChannelCode, []));

        var tester = testers.FirstOrDefault(t => t.Channel == channelType);
        if (tester is null)
        {
            return TypedResults.Ok(new ChannelTestResponse(
                false, $"{channelType} has no connection test.", ChannelConnectionTestCodes.NotTestable));
        }

        var result = await tester.TestAsync(GetTenantId(context), ct);
        return TypedResults.Ok(new ChannelTestResponse(result.Success, result.Message, result.Code, result.VerifiedName));
    }

    private static TenantId GetTenantId(HttpContext context)
    {
        if (context.Items.TryGetValue("TenantId", out var val) && val is TenantId tid)
            return tid;

        throw new InvalidOperationException("Tenant ID not resolved");
    }
}

// ─── Request DTOs ─────────────────────────────────────────────────────────────

/// <summary>
/// <c>PUT /admin/channels/{channel}</c>. <paramref name="Credentials"/> merges into what is stored: an omitted
/// key or a blank value keeps the stored value, a value replaces it, <see langword="null"/> removes the key.
/// </summary>
internal sealed record UpdateChannelConfigRequest(bool IsActive, Dictionary<string, string?>? Credentials);

// ─── Response DTOs (whatsapp-works-for-real D15: no credential value ever leaves the API) ──────────────────

/// <summary>Whether one credential key holds a non-blank value. The value itself is never returned.</summary>
internal sealed record ChannelCredentialStatus(string Key, bool IsSet);

/// <summary>A tenant's configuration of one channel, credentials redacted to <c>{key, isSet}</c>.</summary>
/// <param name="Channel">The channel name, e.g. <c>WhatsApp</c>.</param>
/// <param name="IsActive">Whether the channel is active for the tenant (false when never configured).</param>
/// <param name="IsConfigured">Whether a configuration row exists for the tenant.</param>
/// <param name="Credentials">Every canonical key of a declared schema then any stored key outside it, or the stored keys otherwise.</param>
internal sealed record ChannelConfigResponse(
    string Channel,
    bool IsActive,
    bool IsConfigured,
    IReadOnlyList<ChannelCredentialStatus> Credentials);
/// <summary>The outcome of <c>POST /admin/channels/{channel}/test</c>.</summary>
/// <param name="Success">Whether the provider accepted the tenant's configuration.</param>
/// <param name="Message">Human-readable outcome; on a provider rejection, the provider's own message.</param>
/// <param name="Code">On failure: <c>channel-not-configured</c>, <c>not-testable</c>, <c>provider-rejected</c> or <c>provider-unreachable</c>.</param>
/// <param name="VerifiedName">The provider's display name for the account (WhatsApp: the number's verified name).</param>
internal sealed record ChannelTestResponse(bool Success, string Message, string? Code = null, string? VerifiedName = null);
/// <summary>A channel a conversation can be started on.</summary>
/// <param name="Channel">The channel, in the form <c>POST /conversations</c> takes as <c>channel</c>.</param>
internal sealed record AvailableChannelDto(ChannelType Channel);

// ADR-0026 Phase A.2 — typed replacement for anonymous-type AuditChanges payload.
internal sealed record ChannelChangeAudit(string Channel, bool IsActive);
