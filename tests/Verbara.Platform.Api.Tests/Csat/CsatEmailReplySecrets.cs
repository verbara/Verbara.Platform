using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Platform.Api.Services;

namespace Verbara.Platform.Api.Tests.Csat;

/// <summary>
/// <see cref="CsatEmailReplyTokenSecret"/> instances for tests that build <see cref="CsatConversationEndSource"/>
/// themselves (csat-email-reply-secret-is-required, design D-gate).
/// </summary>
internal static class CsatEmailReplySecrets
{
    /// <summary>A 44-byte value: email qualifies as a survey channel.</summary>
    public const string UsableValue = "csat-email-reply-secret-for-tests-0123456789";

    /// <summary>A secret holding <see cref="UsableValue"/>.</summary>
    public static CsatEmailReplyTokenSecret Usable(ILogger<CsatEmailReplyTokenSecret>? logger = null) => With(UsableValue, logger);

    /// <summary>A secret that is not set: email does not qualify as a survey channel.</summary>
    public static CsatEmailReplyTokenSecret Unset(ILogger<CsatEmailReplyTokenSecret>? logger = null) => With(null, logger);

    /// <summary>A secret over <paramref name="value"/> (<see langword="null"/> = not set).</summary>
    public static CsatEmailReplyTokenSecret With(string? value, ILogger<CsatEmailReplyTokenSecret>? logger = null) =>
        new(
            new ConfigurationBuilder()
                .AddInMemoryCollection(value is null ? [] : [new KeyValuePair<string, string?>(CsatEmailReplyTokenSecret.SettingName, value)])
                .Build(),
            logger ?? NullLogger<CsatEmailReplyTokenSecret>.Instance);
}
