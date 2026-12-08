using System.Text;

namespace Verbara.Platform.Api;

/// <summary>
/// The service key the Api accepts in Production (<c>Services:ServiceKey</c>, sent by Realtime and the mail
/// service as <c>X-Service-Key</c>). The production check in <c>Program.cs</c> refuses an empty key inline and
/// asks this policy about any other: a key shorter than <see cref="MinimumBytes"/> bytes of UTF-8, or one that a
/// tracked file of this repository has shipped, is refused. No message carries the key's value.
/// </summary>
/// <remarks>
/// <c>scripts/check-env-example-startup-settings.py</c> reads <see cref="MinimumBytes"/> and
/// <see cref="ShippedKeys"/> from this file, so a shipped stack that sets a refused key fails CI. Keep both as
/// literals.
/// </remarks>
internal static class ServiceKeyPolicy
{
    /// <summary>The shortest key accepted, in UTF-8 bytes; <c>openssl rand -hex 32</c> gives 64.</summary>
    public const int MinimumBytes = 32;

    /// <summary>Every literal service key a tracked file of this repository has shipped. Never remove one.</summary>
    public static readonly string[] ShippedKeys =
    [
        "platform_internal_secret",
        "r55-staging-service-key-change-in-prod",
        "demo-service-key-2026",
        "soak-aot-service-key-0x20260520",
        "CHANGE_ME_32_CHARS_OF_BASE64_RANDOM",
        "ci-openapi-export-key",
        "ci-graceful-stop-key",
    ];

    /// <summary>Why the Api refuses <paramref name="serviceKey"/> in Production, or <c>null</c> when it accepts it.</summary>
    /// <param name="serviceKey">A non-empty key; the caller refuses an empty one itself.</param>
    public static string? RefusalFor(string serviceKey)
    {
        if (ShippedKeys.Contains(serviceKey, StringComparer.Ordinal))
        {
            return "Services:ServiceKey is a key this repository has shipped, so anyone who reads it knows it; " +
                "replace it with a generated one (openssl rand -hex 32) and set the same value on every service";
        }

        if (Encoding.UTF8.GetByteCount(serviceKey) < MinimumBytes)
        {
            return $"Services:ServiceKey must be at least {MinimumBytes} bytes of UTF-8; " +
                "generate one with openssl rand -hex 32 and set the same value on every service";
        }

        return null;
    }
}
