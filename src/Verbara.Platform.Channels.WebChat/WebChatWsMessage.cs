using System.Text.Json.Serialization;
using Verbara.Platform.Conversations;

namespace Verbara.Platform.Channels.WebChat;

/// <summary>
/// Server to Client WebSocket message envelope.
/// </summary>
public sealed record WebChatWsMessage(string Type, MessageEnvelope? Data);

/// <summary>
/// Client to Server WebSocket message (text only).
/// </summary>
public sealed record WebChatClientMessage(string Type, string? Text);

/// <summary>
/// Server to Client: the token-free hint that a CSAT survey was solicited for <paramref name="ConversationId"/>
/// (<c>{"type":"csat_requested","conversationId":…}</c>, the <c>hint</c> of <c>csat-webchat-frames.v1.json</c>).
/// Best effort, sent only to a session on the replica that recorded the solicitation; the widget answers it with a
/// <see cref="WebChatCsatFrames.ContextRequestType"/> frame. It never carries the token.
/// </summary>
public sealed record WebChatCsatHintFrame(string Type, string ConversationId)
{
    /// <summary>The hint for <paramref name="conversationId"/>.</summary>
    public static WebChatCsatHintFrame For(string conversationId) => new(WebChatCsatFrames.HintType, conversationId);
}

/// <summary>
/// Server to Client: the answer to a <c>csat_context_request</c> frame (<c>csat-webchat-context.v1.json</c>):
/// <c>{"type":"csat_context","context":{…}}</c>, or <c>{"type":"csat_context","context":null}</c> when the session has
/// no pending solicitation. <see cref="Context"/> is written also when null, unlike the context's default.
/// </summary>
public sealed record WebChatCsatContextFrame(
    string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WebChatCsatContext? Context)
{
    /// <summary>The answer carrying <paramref name="context"/>, or the <c>none</c> answer when it is null.</summary>
    public static WebChatCsatContextFrame For(WebChatCsatContext? context) => new(WebChatCsatFrames.ContextType, context);
}

/// <summary>
/// The six fields the rating panel echoes into the webchat capture: the Platform-minted <c>responseToken</c> (opaque to
/// the widget) and the survey, question, channel, queue and conversation it was minted for.
/// </summary>
public sealed record WebChatCsatContext(
    string ResponseToken,
    string SurveyId,
    string QuestionId,
    string Channel,
    string QueueName,
    string ConversationId);

/// <summary>The <c>type</c> values of the webchat CSAT frames.</summary>
public static class WebChatCsatFrames
{
    /// <summary>Server to Client hint: a survey was solicited.</summary>
    public const string HintType = "csat_requested";

    /// <summary>Client to Server: the visitor asks for its pending survey.</summary>
    public const string ContextRequestType = "csat_context_request";

    /// <summary>Server to Client: the answer to <see cref="ContextRequestType"/>.</summary>
    public const string ContextType = "csat_context";
}
