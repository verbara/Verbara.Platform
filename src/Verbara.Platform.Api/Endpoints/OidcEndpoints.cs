using System.Security.Claims;
using System.Text.Json;
using Verbara.Platform.Api.Auth;
using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Platform.Api.Serialization;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Core;
using Verbara.Platform.Identity;
using Verbara.Platform.Identity.Mfa;
using Verbara.Platform.Identity.OidcTokenExchange;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Verbara.Sdk.Pro.MultiTenant;

namespace Verbara.Platform.Api.Endpoints;

internal static partial class OidcEndpoints
{
    private const string StateCookieName = "oidc_state";
    private const string ProtectorPurpose = "OidcFlowState";
    private const string LoggerCategory = "Verbara.Platform.Api.Endpoints.Oidc";

    // The console shows its text for this code. One code covers every reason: to the person they are one fact.
    private const string EmailNotVerifiedCode = "oidc-email-not-verified";
    private static readonly TimeSpan FlowTimeout = TimeSpan.FromMinutes(5);

    public static void MapOidcEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/auth/oidc")
            .RequirePlanFeature(PlanFeature.OidcSso);

        group.MapGet("/login", OidcLogin).AllowAnonymous();
        group.MapGet("/callback", OidcCallback).AllowAnonymous();
        group.MapPost("/logout", OidcLogout).RequireAuthorization();
    }

    private static async Task<IResult> OidcLogin(
        HttpContext context,
        [FromServices] ITenantAuthConfigStore configStore,
        [FromServices] IDataProtectionProvider dataProtection,
        [FromServices] IConfiguration configuration,
        string? tenant_id,
        string? return_url,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenant_id))
            return Results.BadRequest(new ErrorResponse("tenant_id query parameter is required"));

        var config = await configStore.GetAsync(tenant_id, ct);
        if (config is null || !config.OidcEnabled || string.IsNullOrEmpty(config.OidcAuthority))
            return Results.BadRequest(new ErrorResponse("OIDC is not enabled for this tenant"));

        // The provider sends the user, and the authorization code, back to redirect_uri: it is the
        // configured console address, never the request's Host, which the sender chooses.
        var publicBaseUrl = await PublicBaseUrl.ResolveForTenantAsync(context, configuration, tenant_id, ct);
        if (publicBaseUrl is null)
            return SignInUnavailable(context, configuration, tenant_id);

        var codeVerifier = OidcTokenExchangeService.GenerateCodeVerifier();
        var codeChallenge = OidcTokenExchangeService.ComputeCodeChallenge(codeVerifier);
        var nonce = OidcTokenExchangeService.GenerateNonce();
        var state = OidcTokenExchangeService.GenerateNonce();

        var flowState = new OidcFlowState
        {
            CodeVerifier = codeVerifier,
            Nonce = nonce,
            TenantId = tenant_id,
            // The sign-in's result goes back to this URL: it must be on the console (see SignInReturnUrl).
            ReturnUrl = PublicBaseUrl.SignInReturnUrl(return_url, publicBaseUrl),
            ExpiresAtUnix = DateTimeOffset.UtcNow.Add(FlowTimeout).ToUnixTimeSeconds(),
        };

        var protector = dataProtection.CreateProtector(ProtectorPurpose);
        var serialized = JsonSerializer.Serialize(flowState, OidcJsonContext.Default.OidcFlowState);
        var encrypted = protector.Protect(serialized);

        context.Response.Cookies.Append(StateCookieName, encrypted, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/api/auth/oidc",
            MaxAge = FlowTimeout,
        });

        var redirectUri = PublicBaseUrl.OidcRedirectUri(publicBaseUrl);
        var authorizationUrl = $"{config.OidcAuthority.TrimEnd('/')}/authorize" +
            $"?client_id={Uri.EscapeDataString(config.OidcClientId ?? "")}" +
            $"&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&scope=openid%20profile%20email" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256" +
            $"&nonce={Uri.EscapeDataString(nonce)}" +
            $"&state={Uri.EscapeDataString(state)}";

        return Results.Redirect(authorizationUrl);
    }

    private static async Task<IResult> OidcCallback(
        HttpContext context,
        [FromServices] ITenantAuthConfigStore configStore,
        [FromServices] IUserStore userStore,
        [FromServices] IOidcTokenExchangeService tokenExchange,
        [FromServices] IOidcUserProvisioningService provisioning,
        [FromServices] IDataProtectionProvider dataProtection,
        [FromServices] IMfaPolicyEvaluator mfaEvaluator,
        [FromServices] IMfaPendingCache mfaCache,
        [FromServices] IConfiguration configuration,
        [FromServices] ITenantStore tenantStore,
        JwtTokenService jwtService,
        RefreshTokenService refreshService,
        AuthEventService authEvents,
        string? code,
        string? error,
        string? error_description,
        CancellationToken ct)
    {
        var (flowState, stateError) = DecryptFlowState(context, dataProtection);
        if (stateError is not null)
            return stateError;

        var tenantId = flowState!.TenantId;
        var ip = context.Connection.RemoteIpAddress?.ToString();
        var ua = context.Request.Headers.UserAgent.FirstOrDefault();

        // A tenant that is not serving is refused before the code is exchanged, so the refused sign-in
        // creates, links or stamps no user. CompleteOidcLoginAsync checks again for its other callers.
        if (await TenantServingGate.RefusedStatusAsync(tenantStore, tenantId, ct) is { } tenantStatus)
        {
            await authEvents.LogAsync(tenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua,
                new Dictionary<string, string> { ["reason"] = TenantServingGate.DenialReason(tenantStatus) }, ct);
            return Results.Unauthorized();
        }

        if (!string.IsNullOrEmpty(error))
        {
            await authEvents.LogAsync(tenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua, null, ct);
            var errorMsg = string.IsNullOrEmpty(error_description)
                ? $"OIDC provider error: {error}"
                : $"OIDC provider error: {error} — {error_description}";
            return Results.BadRequest(new ErrorResponse(errorMsg));
        }

        if (string.IsNullOrEmpty(code))
        {
            await authEvents.LogAsync(tenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua, null, ct);
            return Results.BadRequest(new ErrorResponse("Missing authorization code"));
        }

        var config = await configStore.GetAsync(tenantId, ct);
        if (config is null || !config.OidcEnabled)
        {
            await authEvents.LogAsync(tenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua, null, ct);
            return Results.BadRequest(new ErrorResponse("OIDC is not enabled for this tenant"));
        }

        // The token request repeats the redirect_uri the authorization request sent (OidcLogin).
        var publicBaseUrl = await PublicBaseUrl.ResolveForTenantAsync(context, configuration, tenantId, ct);
        if (publicBaseUrl is null)
        {
            await authEvents.LogAsync(tenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua, null, ct);
            return SignInUnavailable(context, configuration, tenantId);
        }

        var redirectUri = PublicBaseUrl.OidcRedirectUri(publicBaseUrl);

        OidcTokenResponse tokenResponse;
        try
        {
            tokenResponse = await tokenExchange.ExchangeCodeAsync(
                config.OidcAuthority!, code, flowState.CodeVerifier,
                redirectUri, config.OidcClientId ?? "", config.OidcClientSecret ?? "", ct);
        }
        catch (Exception ex)
        {
            await authEvents.LogAsync(tenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua, null, ct);
            RejectedRequestLog.Write(context, "oidc-token-exchange", ex);
            return Results.BadRequest(new ErrorResponse("OIDC token exchange failed."));
        }

        OidcClaimsResult claims;
        try
        {
            claims = await tokenExchange.ValidateIdTokenAsync(
                tokenResponse.IdToken, config.OidcAuthority!,
                config.OidcClientId ?? "", flowState.Nonce, ct);
        }
        catch (Exception ex)
        {
            await authEvents.LogAsync(tenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua, null, ct);
            RejectedRequestLog.Write(context, "oidc-id-token-validation", ex);
            return Results.BadRequest(new ErrorResponse("OIDC ID token validation failed."));
        }

        var provisioned = await provisioning.ProvisionOrUpdateAsync(tenantId, claims, config, ct);
        if (provisioned.Refusal is { } refusal)
            return await RefuseLinkAsync(context, authEvents, flowState, refusal, publicBaseUrl, ip, ua, ct);

        if (provisioned.User is not { } user)
        {
            await authEvents.LogAsync(tenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua, null, ct);
            return Results.Unauthorized();
        }

        // Recorded before the checks below: the link stands even when the account may not sign in.
        if (provisioned.Link is { } link)
        {
            await authEvents.LogAsync(tenantId, user.UserId.Value, AuthEventTypes.OidcAccountLinked, ip, ua,
                new Dictionary<string, string>
                {
                    ["email_basis"] = link.Basis == OidcEmailBasis.Verified ? "verified" : "trusted",
                    ["replaced_subject"] = link.ReplacedSubject ? "true" : "false",
                }, ct);
        }

        // The account- and tenant-status checks live in CompleteOidcLoginAsync, the step that issues tokens or
        // an MFA challenge, so no caller of that step can skip it.
        return await CompleteOidcLoginAsync(context, jwtService, refreshService, authEvents, mfaEvaluator, mfaCache, tenantStore, user, flowState, publicBaseUrl, ip, ua, ct);
    }

    /// <summary>
    /// Sends the person back to the console with a code. The callback is a page load, so an error status would leave
    /// them on a blank page. The reason goes to the tenant's authentication events and to the log, never to the
    /// answer, and neither names an account. It is not a failed attempt: nothing counts toward lockout.
    /// </summary>
    private static async Task<IResult> RefuseLinkAsync(
        HttpContext context, AuthEventService authEvents, OidcFlowState flowState, OidcLinkRefusal refusal,
        string publicBaseUrl, string? ip, string? ua, CancellationToken ct)
    {
        var reason = refusal switch
        {
            OidcLinkRefusal.EmailClaimMissing => "email_claim_missing",
            OidcLinkRefusal.EmailAddressDiffers => "email_address_differs",
            _ => "email_not_verified",
        };
        await authEvents.LogAsync(flowState.TenantId, null, AuthEventTypes.OidcLoginFailure, ip, ua,
            new Dictionary<string, string> { ["reason"] = reason }, ct);
        LogLinkRefused(
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory),
            flowState.TenantId, reason);

        return Results.Redirect(
            $"{PublicBaseUrl.SignInReturnUrl(flowState.ReturnUrl, publicBaseUrl)}#oidc_refused" +
            $"&code={EmailNotVerifiedCode}" +
            $"&tenant_id={Uri.EscapeDataString(flowState.TenantId)}");
    }

    [LoggerMessage(EventId = 7528, Level = LogLevel.Warning,
        Message = "Single sign-on refused for tenant '{TenantId}': the identity provider's e-mail address cannot link an account ({Reason}). The tenant setting oidcTrustEmailWithoutVerifiedClaim excuses only email_claim_missing.")]
    private static partial void LogLinkRefused(ILogger logger, string tenantId, string reason);

    /// <summary>
    /// Refuses a sign-in step that has no configured console address to put in redirect_uri; the
    /// request's Host is never used in its place.
    /// </summary>
    private static IResult SignInUnavailable(HttpContext context, IConfiguration configuration, string tenantId)
    {
        PublicBaseUrl.LogOidcSignInRefused(context, configuration, tenantId);
        return Results.Json(
            new ErrorResponse(
                $"Single sign-on is unavailable: the platform's public address ({PublicBaseUrl.ConfigurationKey}) is not set to a valid URL."),
            ApiJsonContext.Default.ErrorResponse,
            statusCode: StatusCodes.Status500InternalServerError);
    }

    private static (OidcFlowState? State, IResult? Error) DecryptFlowState(
        HttpContext context, IDataProtectionProvider dataProtection)
    {
        var encryptedState = context.Request.Cookies[StateCookieName];
        context.Response.Cookies.Delete(StateCookieName, new CookieOptions { Path = "/api/auth/oidc" });

        if (string.IsNullOrEmpty(encryptedState))
            return (null, Results.BadRequest(new ErrorResponse("Missing OIDC state cookie — flow may have expired")));

        OidcFlowState flowState;
        try
        {
            var protector = dataProtection.CreateProtector(ProtectorPurpose);
            var decrypted = protector.Unprotect(encryptedState);
            flowState = JsonSerializer.Deserialize(decrypted, OidcJsonContext.Default.OidcFlowState)
                ?? throw new InvalidOperationException("Null deserialization");
        }
        catch
        {
            return (null, Results.BadRequest(new ErrorResponse("Invalid OIDC state cookie — possible tampering")));
        }

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > flowState.ExpiresAtUnix)
            return (null, Results.BadRequest(new ErrorResponse("OIDC flow expired — please try again")));

        return (flowState, null);
    }

    // Visibility elevated to internal so Verbara.Platform.Api.Tests (InternalsVisibleTo)
    // can directly exercise the MFA gate in unit tests without spinning up WebApplicationFactory.
    internal static async Task<IResult> CompleteOidcLoginAsync(
        HttpContext context, JwtTokenService jwtService, RefreshTokenService refreshService,
        AuthEventService authEvents, IMfaPolicyEvaluator mfaEvaluator, IMfaPendingCache mfaCache,
        ITenantStore tenantStore, User user, OidcFlowState flowState, string publicBaseUrl, string? ip, string? ua, CancellationToken ct)
    {
        var tenantId = flowState.TenantId;

        // Every redirect below carries the result in its fragment. The login endpoint already held
        // return_url to the console; a state cookie issued before it did is checked here again.
        var returnUrl = PublicBaseUrl.SignInReturnUrl(flowState.ReturnUrl, publicBaseUrl);

        // An IdP vouching for the identity says nothing about the account here: one that may not
        // authenticate gets neither tokens nor an MFA challenge.
        if (!user.CanAuthenticate)
        {
            await authEvents.LogAsync(tenantId, user.UserId.Value, AuthEventTypes.OidcLoginFailure, ip, ua,
                new Dictionary<string, string> { ["reason"] = AccountStatusGate.DenialReason(user) }, ct);
            return Results.Unauthorized();
        }

        // Nor does it say anything about the tenant: one that is not serving gets the same answer.
        if (await TenantServingGate.RefusedStatusAsync(tenantStore, tenantId, ct) is { } tenantStatus)
        {
            await authEvents.LogAsync(tenantId, user.UserId.Value, AuthEventTypes.OidcLoginFailure, ip, ua,
                new Dictionary<string, string> { ["reason"] = TenantServingGate.DenialReason(tenantStatus) }, ct);
            return Results.Unauthorized();
        }

        // v1.9.2 Frente C — P0: enforce tenant MFA policy on OIDC callback.
        // OIDC SSO was previously exempt from MFA policy enforcement that already
        // applied to password login, API-key login, and refresh. An attacker who
        // could authenticate via an OIDC provider bypassed the tenant's
        // required_all / required_for_roles policy entirely.
        var policyRequiresMfa = await mfaEvaluator.RequiresMfaAsync(tenantId, user.Role, ct);

        // Case A: policy requires MFA + user not enrolled → redirect to enrollment-required fragment.
        // The frontend intercepts #oidc_mfa_enrollment_required and drives the enrollment wizard.
        if (policyRequiresMfa && !user.MfaEnabled)
        {
            await authEvents.LogAsync(tenantId, user.UserId.Value, AuthEventTypes.OidcLoginFailure, ip, ua,
                new Dictionary<string, string> { ["reason"] = "mfa_enrollment_required" }, ct);
            return Results.Redirect(
                $"{returnUrl}#oidc_mfa_enrollment_required" +
                $"&tenant_id={Uri.EscapeDataString(tenantId)}" +
                $"&email={Uri.EscapeDataString(user.Email)}");
        }

        // Case B: user has MFA enrolled → create pending challenge + redirect.
        // The frontend intercepts #oidc_mfa_challenge and POSTs to /auth/mfa/verify.
        if (user.MfaEnabled)
        {
            var challengeToken = await AuthEndpoints.GenerateMfaChallengeTokenAndStoreAsync(
                user.UserId.Value, tenantId, mfaCache, ct);
            return Results.Redirect(
                $"{returnUrl}#oidc_mfa_challenge" +
                $"&challenge_token={Uri.EscapeDataString(challengeToken)}" +
                $"&tenant_id={Uri.EscapeDataString(tenantId)}");
        }

        // Case C: no MFA required and user not enrolled → existing token issuance (unchanged).
        IReadOnlySet<string>? permissions = null;
        var resolver = context.RequestServices.GetService<PermissionResolver>();
        if (resolver is not null)
        {
            try { permissions = await resolver.ResolveAsync(user.TenantId, user.UserId, ct); }
            catch { /* permissions resolved at authorization time */ }
        }

        var (accessToken, expiresAt) = await jwtService.GenerateAccessTokenAsync(user, permissions, ct);
        var (rawRefreshToken, _) = await refreshService.GenerateAsync(
            user.UserId.Value, user.TenantId.Value, ip, ua, ct);

        RefreshTokenCookie.Append(context, rawRefreshToken);

        await authEvents.LogAsync(tenantId, user.UserId.Value, AuthEventTypes.OidcLoginSuccess, ip, ua, null, ct);

        var callbackUrl = $"{returnUrl}#oidc_callback" +
            $"&access_token={Uri.EscapeDataString(accessToken)}" +
            $"&expires_at={Uri.EscapeDataString(expiresAt.ToString("O"))}" +
            $"&tenant_id={Uri.EscapeDataString(tenantId)}" +
            $"&user_id={Uri.EscapeDataString(user.UserId.Value)}" +
            $"&email={Uri.EscapeDataString(user.Email)}" +
            $"&display_name={Uri.EscapeDataString(user.DisplayName)}" +
            $"&role={Uri.EscapeDataString(user.Role.ToString().ToLowerInvariant())}";

        return Results.Redirect(callbackUrl);
    }

    // Visibility elevated to internal so Verbara.Platform.Api.Tests (InternalsVisibleTo)
    // can directly assert the refresh cookie is deleted on the versioned auth path,
    // consistent with the sibling CompleteOidcLoginAsync / AuthEndpoints.Logout seams.
    internal static async Task<Ok<MessageResponse>> OidcLogout(
        HttpContext context,
        RefreshTokenService refreshService,
        AuthEventService authEvents,
        CancellationToken ct)
    {
        var tenantId = context.User.FindFirst("tid")?.Value
            ?? context.User.FindFirst("tenant_id")?.Value;
        var userId = context.User.FindFirst("user_id")?.Value
            ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        var rawToken = context.Request.Cookies[RefreshTokenCookie.Name];
        if (!string.IsNullOrEmpty(rawToken))
            await refreshService.RevokeAsync(rawToken, ct);

        if (tenantId is not null)
        {
            var ip = context.Connection.RemoteIpAddress?.ToString();
            var ua = context.Request.Headers.UserAgent.FirstOrDefault();
            await authEvents.LogAsync(tenantId, userId, "oidc_logout", ip, ua, null, ct);
        }

        RefreshTokenCookie.Delete(context);
        return TypedResults.Ok(new MessageResponse("Logged out"));
    }
}
