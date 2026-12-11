using System.Security.Cryptography;

namespace OpenWA.Agent.Infrastructure.Security;

/// <summary>
/// Time-based one-time passwords (RFC 6238, HMAC-SHA1, 30 s steps), the codes shown by
/// authenticator apps such as Authy or Google Authenticator.
/// </summary>
public static class Totp
{
    public const int StepSeconds = 30;

    /// <summary>The time step (counter) a moment falls in.</summary>
    public static long StepOf(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>The code for a given step.</summary>
    public static string Code(byte[] secret, long step, int digits = 6)
    {
        Span<byte> counter = stackalloc byte[8];
        for (var i = 7; i >= 0; i--)
        {
            counter[i] = (byte)(step & 0xff);
            step >>= 8;
        }
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(secret, counter, hash);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        var mod = (int)Math.Pow(10, digits);
        return (binary % mod).ToString().PadLeft(digits, '0');
    }

    /// <summary>
    /// The step whose code matches, accepting one step of clock drift either way, or null.
    /// The comparison takes the same time whether or not the digits match.
    /// </summary>
    public static long? Verify(byte[] secret, string code, DateTimeOffset now, int window = 1)
    {
        if (code.Length != 6 || !code.All(char.IsAsciiDigit)) return null;
        var current = StepOf(now);
        long? match = null;
        for (var step = current - window; step <= current + window; step++)
        {
            var expected = Code(secret, step);
            if (CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(expected), System.Text.Encoding.ASCII.GetBytes(code)))
            {
                match ??= step;
            }
        }
        return match;
    }

    /// <summary>Decodes an RFC 4648 Base32 secret (spaces, dashes and padding are ignored).</summary>
    public static byte[] DecodeBase32(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var clean = text.ToUpperInvariant().Where(c => c is not (' ' or '-' or '=' or '\r' or '\n')).ToArray();
        var bytes = new List<byte>(clean.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in clean)
        {
            var value = alphabet.IndexOf(c);
            if (value < 0) throw new FormatException($"Invalid Base32 character '{c}'.");
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)((buffer >> bits) & 0xff));
            }
        }
        return bytes.ToArray();
    }
}
