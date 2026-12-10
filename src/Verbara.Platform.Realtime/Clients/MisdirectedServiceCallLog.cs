using Microsoft.Extensions.Logging;

namespace Verbara.Platform.Realtime.Clients;

/// <summary>
/// The one error each service client logs when Platform.Api answers 421 Misdirected Request: service routes answer
/// only on the Api's internal port, so <c>Services:PlatformApi:BaseUrl</c> points at the wrong port. Each client
/// otherwise keeps its own non-success behaviour (service-routes-listen-inside, design D9).
/// </summary>
internal static partial class MisdirectedServiceCallLog
{
    [LoggerMessage(EventId = 7315, Level = LogLevel.Error,
        Message = "[SERVICE-ROUTES] Platform.Api answered 421 to {Route}: service routes answer only on the Api's internal port (5001 by default). Set Services:PlatformApi:BaseUrl (Services__PlatformApi__BaseUrl) to that port, http://platform-api:5001 in Compose; it is {BaseAddress}")]
    public static partial void PublicPortAddressed(ILogger logger, string route, string baseAddress);
}

