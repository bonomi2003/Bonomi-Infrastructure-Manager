using System.Security.Cryptography;
using System.Text;

namespace Bonomi.BIM.Domain;

internal static class Hashing
{
    public static string Sha256Hex(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string NewSecret(int bytes = 32)
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool FixedTimeEquals(string hexA, string hexB)
        => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hexA), Encoding.ASCII.GetBytes(hexB));
}
