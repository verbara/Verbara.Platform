using System.Net.WebSockets;
using System.Text.Json;
using Verbara.Platform.Api.Endpoints.Shared;
using Verbara.Platform.Api.Middleware;
using Verbara.Platform.Api.Services;
using Verbara.Platform.Channels.Core;
using Verbara.Platform.Channels.Core.Pipeline;
using Verbara.Platform.Channels.WebChat;
using Verbara.Platform.Conversations;
using Verbara.Platform.Conversations.Services;
using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Verbara.Platform.Api.Endpoints;

internal static partial class WebChatEndpoints
{
    /// <summary>
    /// A session request. <c>visitorId</c> is the widget's per-browser id, <c>visitorName</c> and <c>visitorEmail</c> are
    /// form data, which never find a contact, <c>pageContext</c> is accepted and not stored, and <c>identityToken</c> is
    /// the token the tenant's site signs for its logged-in customer.
    /// </summary>
    /// <param name="TenantId">The tenant the session belongs to.</param>
    /// <param name="VisitorId">
    /// The widget's per-browser id. It finds a contact only when it is a random version-4 GUID and the host sets
    /// <c>WebChat:VisitorIdentity:Level1Enabled</c>; otherwise it counts as absent. It is not used when
    /// <c>identityToken</c> verifies.
    /// </param>
    /// <param name="VisitorName">
    /// Form data, at most 200 characters (longer is cut). Fills the contact's first name when it has none. Not used when
    /// <c>identityToken</c> verifies: a verified contact takes its name from the token.
    /// </param>
    /// <param name="VisitorEmail">
    /// Form data, at most 320 characters (longer is dropped). Stored as the contact custom field <c>webchatEmail</c> when
    /// the contact has none. It is never an Email channel address. Not used when <c>identityToken</c> verifies: a verified
    /// contact takes its e-mail from the token.
    /// </param>
    /// <param name="PageContext">Accepted and not stored.</param>
    /// <param name="IdentityToken">
    /// The compact JWT, HS256, that the tenant's site signs with its <c>identityTokenSecret</c>. When it verifies, the
    /// session is <c>Verified</c>. A refused token does not refuse the session.
    /// </param>
    internal sealed record CreateSessionRequest(
        string TenantId,
        string? VisitorId = null,
        string? VisitorName = null,
        string? VisitorEmail = null,
        CreateSessionPageContext? PageContext = null,
        string? IdentityToken = null);

    /// <summary>The page a session request came from. Accepted and not stored.</summary>
    internal sealed record CreateSessionPageContext(string? Url = null, string? Title = null, string? Referrer = null);

    /// <summary>
    /// A created WebChat session: its transport handle (<c>sessionId</c>, <c>wsUrl</c>) and the visitor's
    /// identity — its <c>webchat-</c> visitor address, the contact carrying it, that contact's new conversation and how
    /// far the contact's identity is known. <c>identityTokenRefusal</c> names why a token that was sent was not honoured;
    /// the session still opens (spec <c>webchat-visitor-identity</c>).
    /// </summary>
    /// <param name="SessionId">The session's id.</param>
    /// <param name="WsUrl">The path of the session's WebSocket.</param>
    /// <param name="VisitorAddress">This session's own address, <c>webchat-</c> and 32 hex digits, new on every session. It is the conversation's reply destination.</param>
    /// <param name="ContactId">The contact carrying the session's address. Every session of one identity key returns the same contact.</param>
    /// <param name="ConversationId">The conversation this session created. It is always a new one.</param>
    /// <param name="IdentityLevel">
    /// <c>Verified</c> when <c>identityToken</c> verified, <c>Unverified</c> when <c>visitorId</c> found or created the
    /// contact, <c>Anonymous</c> for a contact of this session alone.
    /// </param>
    /// <param name="IdentityTokenRefusal">
    /// Present only when a non-blank <c>identityToken</c> was refused: <c>identity-token-not-configured</c>,
    /// <c>identity-token-malformed</c>, <c>identity-token-signature-invalid</c>, <c>identity-token-wrong-tenant</c>,
    /// <c>identity-token-lifetime-too-long</c>, <c>identity-token-not-yet-valid</c> or <c>identity-token-expired</c>.
    /// </param>
    internal sealed record CreateSessionResponse(
        string SessionId,
        string WsUrl,
        string VisitorAddress,
        string ContactId,
        string ConversationId,
        ContactIdentityLevel IdentityLevel,
        string? IdentityTokenRefusal = null);
    internal sealed record WebChatMessageRequest(string Text);

    internal static RouteGroupBuilder MapWebChatEndpoints(this RouteGroupBuilder group)
    {
        var webchat = group.MapGroup("/webchat")
            .WithTags("WebChat")
            .AllowAnonymous();

        webchat.MapPost("/sessions", CreateSession)
            .WithSummary("Open a WebChat session for a visitor")
            .WithDescription(
                "Creates the session and a new conversation, and resolves its contact by identity level. An `identityToken` " +
                "that verifies gives `identityLevel` `Verified`. Otherwise a version-4 `visitorId` gives `Unverified`, when the " +
                "host sets `WebChat:VisitorIdentity:Level1Enabled`. Anything else gives `Anonymous`, a contact of this session " +
                "alone. A refused token does not refuse the session: it opens at the level the rest of the request allows, and " +
                "`identityTokenRefusal` names the code.")
            .RequireWebChatRateLimit(WebChatRateLimitPolicy.SessionsPolicy, WebChatRateLimitPolicy.SessionsLimitKey,
                WebChatRateLimitPolicy.DefaultSessionsPerMinutePerIp, ResolveSessionCreateTenantAsync);
        webchat.MapPost("/sessions/{sessionId}/messages", SendRestMessage)
            .RequireWebChatRateLimit(WebChatRateLimitPolicy.MessagesPolicy, WebChatRateLimitPolicy.MessagesLimitKey,
                WebChatRateLimitPolicy.DefaultMessagesPerMinutePerIp, ResolveSessionTenantAsync);

        return group;
    }

    /// <summary>The rate-limit tenant of a session create: the requested tenant, when it exists.</summary>
    private static async ValueTask<string?> ResolveSessionCreateTenantAsync(EndpointFilterInvocationContext invocation)
    {
        var request = invocation.Arguments.OfType<CreateSessionRequest>().FirstOrDefault();
        if (string.IsNullOrWhiteSpace(request?.TenantId))
            return null;

        var tenantStore = invocation.HttpContext.RequestServices.GetRequiredService<ITenantStore>();
        return await tenantStore.GetAsync(request.TenantId, invocation.HttpContext.RequestAborted) is null
            ? null
            : request.TenantId;
    }

    /// <summary>The rate-limit tenant of a message: the tenant of the session it names, when that exists.</summary>
    private static async ValueTask<string?> ResolveSessionTenantAsync(EndpointFilterInvocationContext invocation)
    {
        if (invocation.HttpContext.Request.RouteValues["sessionId"] is not string sessionId)
            return null;

        var sessionManager = invocation.HttpContext.RequestServices.GetRequiredService<WebChatSessionManager>();
        return (await sessionManager.GetSessionAsync(sessionId))?.TenantId.Value;
    }

    /// <summary>Maps the WebSocket endpoint at root level (outside versioned API group).</summary>
    internal static void MapWebChatWebSocket(this WebApplication app)
    {
        app.Map("/ws/webchat/{sessionId}", HandleWebSocket)
            .ExcludeFromDescription();
    }

    private static async Task<Results<Ok<CreateSessionResponse>, NotFound<ErrorResponse>>> CreateSession(
        CreateSessionRequest request,
        [FromServices] ITenantStore tenantStore,
        [FromServices] ITenantChannelConfigStore channelConfigStore,
        [FromServices] IConversationLifecycleService lifecycleService,
        [FromServices] WebChatIdentityTokenVerifier tokenVerifier,
        [FromServices] WebChatSessionIdentityResolver identityResolver,
        [FromServices] WebChatSessionManager sessionManager,
        [FromServices] IClock clock,
        [FromServices] IOptions<WebChatOptions> options,
        CancellationToken ct)
    {
        var tid = new TenantId(request.TenantId);

        var tenant = await tenantStore.GetAsync(request.TenantId, ct);
        if (tenant is null)
            return TenantNotFound();

        // A session needs the tenant's WebChat channel configured and active (Admin -> Channels), the same
        // condition every inbound webhook checks. Without it the answer is the unknown-tenant one.
        var channelConfig = await channelConfigStore.GetAsync(tid, ChannelType.WebChat, ct);
        if (channelConfig is null || !channelConfig.IsActive)
            return TenantNotFound();

        // A refused token never refuses the session: it opens at the level the rest of the request allows and names
        // why, so a broken signer on the tenant's site degrades its chat instead of taking it down.
        WebChatIdentityClaims? claims = null;
        string? tokenRefusal = null;
        if (!string.IsNullOrWhiteSpace(request.IdentityToken))
            (claims, tokenRefusal) = tokenVerifier.Verify(request.IdentityToken, request.TenantId, channelConfig.Credentials, clock.UtcNow);

        var visitorAddress = new ChannelAddress(ChannelType.WebChat, $"webchat-{Guid.NewGuid():N}");
        // While level 1 is off for this host, a visitorId counts as absent: it finds no contact and writes no key.
        var visitorId = options.Value.VisitorLevel1Enabled ? request.VisitorId : null;
        var (contact, identityLevel) = await identityResolver.ResolveAsync(
            tid, visitorAddress, claims, visitorId, request.VisitorName, request.VisitorEmail, ct);

        // Every session opens its own conversation: an open one of the same contact is neither reused nor closed.
        var conversation = await lifecycleService.CreateForWebChatSessionAsync(
            tid, contact.ContactId, visitorAddress, ct);

        var sessionId = await sessionManager.ConnectAsync(
            tid, contact.ContactId, conversation.ConversationId, visitorAddress, clock);

        return TypedResults.Ok(new CreateSessionResponse(
            sessionId,
            $"/ws/webchat/{sessionId}",
            visitorAddress.Address,
            contact.ContactId.Value,
            conversation.ConversationId.Value,
            identityLevel,
            tokenRefusal));
    }

    private static NotFound<ErrorResponse> TenantNotFound() => TypedResults.NotFound(new ErrorResponse("Tenant not found"));

    internal static async Task HandleWebSocket(
        HttpContext context,
        string sessionId,
        [FromServices] WebSocketWebChatTransport transport,
        [FromServices] WebChatSessionManager sessionManager,
        [FromServices] IInboundMessagePipeline pipeline,
        [FromServices] WebChatInboundRouter inboundRouter,
        [FromServices] IClock clock,
        [FromServices] PlatformEventBus eventBus,
        [FromServices] IConversationStore conversations,
        [FromServices] CsatWebChatContextReader csatContext,
        [FromServices] IOptions<WebChatOptions> options,
        [FromServices] ILoggerFactory loggerFactory)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = 400;
            return;
        }

        var session = await sessionManager.GetSessionAsync(sessionId);
        if (session is null)
        {
            context.Response.StatusCode = 404;
            return;
        }

        var ct = context.RequestAborted;
        var ws = await context.WebSockets.AcceptWebSocketAsync();

        // Attaching (re)connects the session — a reload or a network blip re-attaches to the same one — and
        // it stays connected until its LAST socket detaches (spec webchat-visitor-identity).
        if (!await sessionManager.AttachSocketAsync(sessionId, clock))
        {
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Session expired", ct);
            return;
        }

        try
        {
            // The confirmation goes out before the socket is registered, so it never races an agent reply
            // for the socket's single outstanding send.
            var connectedMsg = JsonSerializer.SerializeToUtf8Bytes(
                new WebChatWsMessage("connected", null),
                WebChatJsonContext.Default.WebChatWsMessage);
            await ws.SendAsync(connectedMsg, WebSocketMessageType.Text, true, ct);
            transport.Register(sessionId, ws);

            // Read loop. Each message is read whole (it can span several reads) into a buffer bounded by
            // MaxMessageLength; a message the server cannot use is skipped and the socket stays open, so one bad
            // message never cuts the visitor off from agent replies (spec webchat-visitor-identity).
            var maxLength = options.Value.MaxMessageLength;
            var logger = loggerFactory.CreateLogger(LoggerCategory);
            var reader = new WebChatMessageReader(WebChatMessageReader.MaxMessageBytesFor(maxLength));
            while (ws.State == WebSocketState.Open)
            {
                WebChatInboundFrame frame;
                try
                {
                    frame = await reader.ReadAsync(ws, ct);
                }
                catch (WebSocketException)
                {
                    break;
                }

                if (frame.Kind == WebChatFrameKind.Close)
                    break;

                if (frame.Kind == WebChatFrameKind.Ignored)
                {
                    LogNonTextFrameIgnored(logger, session.TenantId.Value, session.SessionId);
                    continue;
                }

                if (frame.Kind == WebChatFrameKind.Oversized)
                {
                    LogMessageTooLarge(logger, session.TenantId.Value, session.SessionId, maxLength);
                    continue;
                }

                WebChatClientMessage? clientMsg;
                try
                {
                    clientMsg = JsonSerializer.Deserialize(frame.Payload.Span, WebChatJsonContext.Default.WebChatClientMessage);
                }
                catch (JsonException ex)
                {
                    LogMalformedFrame(logger, session.TenantId.Value, session.SessionId, ex);
                    continue;
                }

                if (clientMsg?.Type == "message" && !string.IsNullOrEmpty(clientMsg.Text))
                {
                    if (clientMsg.Text.Length > maxLength)
                    {
                        LogMessageTooLong(logger, session.TenantId.Value, session.SessionId, clientMsg.Text.Length, maxLength);
                        continue;
                    }

                    await sessionManager.TouchAsync(sessionId, clock);
                    var inbound = WebChatMessageAdapter.ToInboundMessage(
                        session,
                        new MessageEnvelope([new TextBlock(clientMsg.Text)]),
                        Guid.NewGuid().ToString("N"),
                        clock.UtcNow);

                    var pipelineResult = await inboundRouter.ProcessInboundAsync(pipeline, inbound, session.TenantId, ct);
                    await inboundRouter.RouteFirstInboundAsync(
                        sessionId, session.TenantId, pipelineResult, inbound.Content, ct);
                }
                else if (clientMsg?.Type == WebChatCsatFrames.ContextRequestType)
                {
                    // The session's newest pending survey, keyed by its own address, never by its current
                    // conversation (csat-reaches-the-customer, design D-webchat). Answered on this socket only.
                    var answer = await csatContext.ReadAsync(session, ct);
                    await transport.SendFrameAsync(
                        sessionId, ws,
                        JsonSerializer.SerializeToUtf8Bytes(answer, WebChatJsonContext.Default.WebChatCsatContextFrame),
                        ct);
                }
                else if (clientMsg?.Type == "typing")
                {
                    // The conversation's agent as it is now, read per frame: a per-socket cache would go stale on every
                    // transfer and accept (contact-history-opens-by-assignment, design D17).
                    var audience = await ConversationAudienceRead.CurrentAsync(
                        conversations, loggerFactory, session.TenantId, session.ConversationId, ct);
                    eventBus.Publish(new ConversationMessageEvent(
                        session.TenantId.Value, session.ConversationId.Value,
                        "", "TypingIndicator", "WebChat") { Audience = audience });
                }
            }
        }
        finally
        {
            transport.Unregister(sessionId, ws);
            await sessionManager.DetachSocketAsync(sessionId);
        }
    }

    private static async Task<Results<Ok<MessageResponse>, NotFound<ErrorResponse>, BadRequest<ErrorResponse>>> SendRestMessage(
        string sessionId,
        WebChatMessageRequest request,
        [FromServices] WebChatSessionManager sessionManager,
        [FromServices] IInboundMessagePipeline pipeline,
        [FromServices] WebChatInboundRouter inboundRouter,
        [FromServices] IClock clock,
        [FromServices] IOptions<WebChatOptions> options,
        CancellationToken ct)
    {
        var session = await sessionManager.GetSessionAsync(sessionId);
        if (session is null || !session.IsConnected)
            return TypedResults.NotFound(new ErrorResponse("Session not found or disconnected"));

        if (string.IsNullOrWhiteSpace(request.Text))
            return TypedResults.BadRequest(new ErrorResponse("Text is required"));

        var maxLength = options.Value.MaxMessageLength;
        if (request.Text.Length > maxLength)
            return TypedResults.BadRequest(new ErrorResponse($"Text exceeds {maxLength} characters"));

        await sessionManager.TouchAsync(sessionId, clock);

        var inbound = WebChatMessageAdapter.ToInboundMessage(
            session,
            new MessageEnvelope([new TextBlock(request.Text)]),
            Guid.NewGuid().ToString("N"),
            clock.UtcNow);

        var pipelineResult = await inboundRouter.ProcessInboundAsync(pipeline, inbound, session.TenantId, ct);
        await inboundRouter.RouteFirstInboundAsync(
            sessionId, session.TenantId, pipelineResult, inbound.Content, ct);

        return TypedResults.Ok(new MessageResponse("Message sent"));
    }

    private const string LoggerCategory = "Verbara.Platform.Api.Endpoints.WebChat";

    [LoggerMessage(EventId = 7540, Level = LogLevel.Warning,
        Message = "WebChat socket message skipped: not valid JSON (tenant={TenantId}, session={SessionId})")]
    private static partial void LogMalformedFrame(ILogger logger, string tenantId, string sessionId, Exception ex);

    [LoggerMessage(EventId = 7541, Level = LogLevel.Warning,
        Message = "WebChat socket message skipped: {Length} characters, over the {MaxLength}-character limit (tenant={TenantId}, session={SessionId})")]
    private static partial void LogMessageTooLong(ILogger logger, string tenantId, string sessionId, int length, int maxLength);

    [LoggerMessage(EventId = 7542, Level = LogLevel.Warning,
        Message = "WebChat socket message skipped: larger than any message of {MaxLength} characters can be (tenant={TenantId}, session={SessionId})")]
    private static partial void LogMessageTooLarge(ILogger logger, string tenantId, string sessionId, int maxLength);

    [LoggerMessage(EventId = 7543, Level = LogLevel.Debug,
        Message = "WebChat socket message skipped: not a text message (tenant={TenantId}, session={SessionId})")]
    private static partial void LogNonTextFrameIgnored(ILogger logger, string tenantId, string sessionId);
}
