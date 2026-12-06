using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// The key webchat CSAT survey tokens are signed and checked with: <c>Csat:WebChatTokenSecret</c>, at least
/// <see cref="MinimumBytes"/> bytes of UTF-8, shared by every replica through configuration (spec csat "Webchat CSAT
/// token secret", design D-token-secret). No other value stands in for it.
/// </summary>
/// <remarks>
/// Read at first use, never at host start, so a deployment that does not offer webchat CSAT still boots. While the
/// setting is unset or shorter than <see cref="MinimumBytes"/>, <see cref="Key"/> is <see langword="null"/>: nothing
/// is minted, no webchat survey is offered and every webchat capture is refused. The first read logs one warning per
/// process naming the setting.
/// </remarks>
internal sealed partial class CsatWebChatTokenSecret
{
    /// <summary>The configuration key of the secret.</summary>
    public const string SettingName = "Csat:WebChatTokenSecret";

    /// <summary>The shortest secret accepted, in UTF-8 bytes.</summary>
    public const int MinimumBytes = 32;

    private readonly Lazy<byte[]?> _key;

    public CsatWebChatTokenSecret(IConfiguration configuration, ILogger<CsatWebChatTokenSecret> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logger);
        _key = new Lazy<byte[]?>(() => Resolve(configuration, logger), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The signing key, or <see langword="null"/> while the secret is unset or too short.</summary>
    public byte[]? Key => _key.Value;

    private static byte[]? Resolve(IConfiguration configuration, ILogger logger)
    {
        var configured = configuration[SettingName];
        if (string.IsNullOrEmpty(configured))
        {
            LogSecretUnset(logger, SettingName);
            return null;
        }

        var key = Encoding.UTF8.GetBytes(configured);
        if (key.Length < MinimumBytes)
        {
            LogSecretTooShort(logger, SettingName, key.Length, MinimumBytes);
            return null;
        }

        return key;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Setting} is not set: webchat CSAT surveys are not offered and webchat ratings are refused until it holds at least 32 bytes")]
    private static partial void LogSecretUnset(ILogger logger, string setting);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Setting} is shorter than 32 bytes ({Length} < {Minimum}): webchat CSAT surveys are not offered and webchat ratings are refused")]
    private static partial void LogSecretTooShort(ILogger logger, string setting, int length, int minimum);
}

/// <summary>Mints the webchat CSAT <c>responseToken</c> the visitor's rating is captured with.</summary>
internal interface ICsatWebChatTokenSigner
{
    /// <summary>
    /// The signed <c>v1.{payload}.{sig}</c> token for <paramref name="payload"/>, or <see langword="null"/> while
    /// <c>Csat:WebChatTokenSecret</c> is unset or too short (no webchat survey is offered then).
    /// </summary>
    string? Mint(CsatWebChatTokenPayload payload);
}

/// <summary>
/// The webchat CSAT token signer and verifier over <see cref="CsatWebChatTokenSecret"/>, resolving the key at the first
/// mint or verification. Without a usable key it mints nothing and verifies nothing.
/// </summary>
internal sealed class DeferredCsatWebChatTokens : ICsatWebChatTokenSigner, ICsatWebChatTokenVerifier
{
    private readonly CsatWebChatTokenSecret _secret;

    public DeferredCsatWebChatTokens(CsatWebChatTokenSecret secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        _secret = secret;
    }

    public string? Mint(CsatWebChatTokenPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var key = _secret.Key;
        return key is null ? null : HmacCsatWebChatTokenVerifier.Sign(key, payload);
    }

    public CsatWebChatToken? Verify(string? token, DateTimeOffset now)
    {
        var key = _secret.Key;
        return key is null ? null : new HmacCsatWebChatTokenVerifier(key).Verify(token, now);
    }
}
