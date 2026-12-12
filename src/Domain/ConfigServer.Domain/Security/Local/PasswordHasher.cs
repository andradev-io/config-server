using System;
using System.Security.Cryptography;

namespace ConfigServer.Domain.Security.Local
{
    /// <summary>
    /// PBKDF2-HMAC-SHA256 password hashes in the form <c>pbkdf2-sha256$iterations$salt$hash</c> (base64). No extra dependency.
    /// </summary>
    public static class PasswordHasher
    {
        public const string Scheme = "pbkdf2-sha256";
        public const int DefaultIterations = 600_000;
        private const int SaltBytes = 16;
        private const int HashBytes = 32;

        // Verified against when the user does not exist, so that a login takes about as long either way.
        private static readonly string DummyHash = Hash("not-a-real-password", DefaultIterations);

        public static string Hash(string password, int iterations = DefaultIterations)
        {
            if (password == null) throw new ArgumentNullException(nameof(password));
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashBytes);
            return $"{Scheme}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        }

        public static bool Verify(string password, string stored)
        {
            if (password == null || string.IsNullOrEmpty(stored)) return false;
            var parts = stored.Split('$');
            if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out var iterations) || iterations < 1) return false;
            try
            {
                var salt = Convert.FromBase64String(parts[2]);
                var expected = Convert.FromBase64String(parts[3]);
                var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>Spends the time of a real verification and returns false.</summary>
        public static bool VerifyDummy(string password)
        {
            Verify(password, DummyHash);
            return false;
        }
    }
}
