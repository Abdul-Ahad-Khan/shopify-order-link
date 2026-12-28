using System.Security.Cryptography;
using System.Text;

namespace OrderLink.Core.Shopify;

public static class WebhookSignature
{
    public static string Sign(ReadOnlySpan<byte> body, string secret) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>
    /// Shopify signs the exact bytes it sends, so this must run on the raw body before any JSON parsing.
    /// Empty secrets are skipped: an empty key would let anyone make a valid signature.
    /// </summary>
    public static bool IsGenuine(ReadOnlySpan<byte> body, string? header, params string?[] secrets)
    {
        Span<byte> sent = stackalloc byte[32];
        if (header is null || !Convert.TryFromBase64String(header, sent, out var length) || length != 32) return false;

        var genuine = false;
        foreach (var secret in secrets)
        {
            if (string.IsNullOrWhiteSpace(secret)) continue;
            genuine |= CryptographicOperations.FixedTimeEquals(
                sent, HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));
        }
        return genuine;
    }
}
