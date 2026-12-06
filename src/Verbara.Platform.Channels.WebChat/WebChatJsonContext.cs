using System.Text.Json.Serialization;

namespace Verbara.Platform.Channels.WebChat;

[JsonSerializable(typeof(WebChatWsMessage))]
[JsonSerializable(typeof(WebChatClientMessage))]
[JsonSerializable(typeof(WebChatCsatHintFrame))]
[JsonSerializable(typeof(WebChatCsatContextFrame))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public partial class WebChatJsonContext : JsonSerializerContext;
