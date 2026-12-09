using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Pro.CsatRunner.Options;
using Verbara.Sdk.Pro.CsatRunner.Tokens;

namespace Verbara.Platform.Api.Services;

/// <summary>
/// The key CSAT survey emails sign their reply address with: <c>Csat:Email:TokenSigningSecret</c>, at least
/// <see cref="MinimumBytes"/> bytes of UTF-8, the same value as the mail service's <c>Imap:TokenSigningSecret</c>
/// (spec csat "CSAT email reply token secret", design D-signer). No other value stands in for it: not
/// <c>Csat:WebChatTokenSecret</c>, not a value derived from the licence path.
/// </summary>
/// <remarks>
/// Read at first use, never at host start, so an Api without the setting still starts. While the setting is unset,
/// empty or shorter than <see cref="MinimumBytes"/>, <see cref="IsUsable"/> is <see langword="false"/>: no email
/// survey is offered (<see cref="CsatConversationEndSource"/>) and nothing is signed. The first read logs one warning
/// per process naming the setting.
/// </remarks>
internal sealed partial class CsatEmailReplyTokenSecret
{
    /// <summary>The configuration key of the secret.</summary>
    public const string SettingName = "Csat:Email:TokenSigningSecret";

    /// <summary>The shortest secret accepted, in UTF-8 bytes.</summary>
    public const int MinimumBytes = 32;

    private readonly Lazy<string?> _value;

    public CsatEmailReplyTokenSecret(IConfiguration configuration, ILogger<CsatEmailReplyTokenSecret> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logger);
        _value = new Lazy<string?>(() => Resolve(configuration, logger), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Whether the secret is set and at least <see cref="MinimumBytes"/> bytes long.</summary>
    public bool IsUsable => _value.Value is not null;

    /// <summary>The secret, or <see langword="null"/> while it is unset, empty or too short.</summary>
    public string? Value => _value.Value;

    private static string? Resolve(IConfiguration configuration, ILogger logger)
    {
        var configured = configuration[SettingName];
        if (string.IsNullOrEmpty(configured))
        {
            LogSecretUnset(logger, SettingName);
            return null;
        }

        var length = Encoding.UTF8.GetByteCount(configured);
        if (length < MinimumBytes)
        {
            LogSecretTooShort(logger, SettingName, length, MinimumBytes);
            return null;
        }

        return configured;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Setting} is not set: CSAT survey emails are not sent until it holds at least 32 bytes, the same value as the mail service's Imap:TokenSigningSecret. It no longer falls back to Csat:WebChatTokenSecret")]
    private static partial void LogSecretUnset(ILogger logger, string setting);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Setting} is shorter than 32 bytes ({Length} < {Minimum}): CSAT survey emails are not sent. It no longer falls back to Csat:WebChatTokenSecret")]
    private static partial void LogSecretTooShort(ILogger logger, string setting, int length, int minimum);
}

/// <summary>
/// The Api's CSAT email reply-token signer: Pro's <see cref="HmacCsatReplyTokenSigner"/>, built from
/// <see cref="CsatEmailReplyTokenSecret"/> the first time a token is signed or checked rather than when the host starts
/// (design D-signer). Registered before <c>AddProCsatRunner</c>, whose <c>TryAddSingleton</c> keeps it. The token format
/// and the HMAC stay in Pro (Platform/ADR-0022 boundary), as on the mail side.
/// </summary>
/// <remarks>
/// While the secret is not usable, <see cref="Sign"/> throws and <see cref="Verify"/> returns <see langword="null"/>.
/// <see cref="CsatConversationEndSource"/> offers no email survey then, so <see cref="Sign"/> is not reached.
/// </remarks>
internal sealed class DeferredCsatEmailReplyTokenSigner : ICsatReplyTokenSigner
{
    private readonly Lazy<HmacCsatReplyTokenSigner?> _signer;

    public DeferredCsatEmailReplyTokenSigner(CsatEmailReplyTokenSecret secret, CsatRunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(options);
        _signer = new Lazy<HmacCsatReplyTokenSigner?>(
            () => secret.Value is { } value ? new HmacCsatReplyTokenSigner(value, options.Email.TokenTtl) : null,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public string Sign(string tenantId, string conversationId, string surveyResponseId, DateTimeOffset issuedAt) =>
        (_signer.Value ?? throw new InvalidOperationException(
            CsatEmailReplyTokenSecret.SettingName +
            " is not set or is shorter than 32 bytes: a CSAT reply token cannot be signed"))
        .Sign(tenantId, conversationId, surveyResponseId, issuedAt);

    /// <inheritdoc />
    public CsatReplyToken? Verify(string token, DateTimeOffset now) => _signer.Value?.Verify(token, now);
}
