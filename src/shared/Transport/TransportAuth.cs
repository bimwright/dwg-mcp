using System;
using System.Security.Cryptography;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>
    /// Cryptographic per-session token generation (32 random bytes, Base64) and constant-time verification.
    /// </summary>
    internal static class TransportAuth
    {
        internal const int TokenByteLength = 32;

        internal static string GenerateToken()
        {
            var bytes = new byte[TokenByteLength];
#if NET
            RandomNumberGenerator.Fill(bytes);
#else
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
#endif
            return Convert.ToBase64String(bytes);
        }

        internal static bool Verify(string expected, string candidate)
        {
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(candidate) || expected.Length != candidate.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < expected.Length; i++)
                diff |= expected[i] ^ candidate[i];
            return diff == 0;
        }
    }
}
