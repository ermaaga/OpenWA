using System.Security.Cryptography;
using System.Text;

namespace OpenWA.Agent.Infrastructure.Security;

/// <summary>
/// Checks the X-OpenWA-Signature header OpenWA adds when its webhook has a secret:
/// "sha256=" + hex(HMAC-SHA256(secret, raw body)).
/// Without this check anyone who can reach the agent's port (e.g. any device on the tailnet,
/// since Tailscale forwards to localhost) could post a fake message "from the owner".
/// </summary>
public static class WebhookSignature
{
    public const string Header = "X-OpenWA-Signature";

    public static string Compute(byte[] body, string secret) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    public static bool IsValid(byte[] body, string? header, string secret)
    {
        if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(secret)) return false;
        var expected = Encoding.ASCII.GetBytes(Compute(body, secret));
        var actual = Encoding.ASCII.GetBytes(header.Trim().ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
