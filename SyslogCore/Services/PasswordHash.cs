using System;
using System.Security.Cryptography;

namespace SyslogHmi.Services
{
    /// <summary>Stores a password so it can be checked but not read back.</summary>
    public static class PasswordHash
    {
        public const int MinLength = 10;
        private const int Iterations = 600_000;

        /// <summary>Text to store: iterations, salt and hash.</summary>
        public static string Create(string password)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            return $"{Iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(Derive(password, salt, Iterations))}";
        }

        public static bool Verify(string password, string stored)
        {
            if (string.IsNullOrEmpty(password) || stored?.Split('.') is not [var iterations, var salt, var hash]) return false;
            try
            {
                return int.TryParse(iterations, out var count) && count > 0 &&
                       CryptographicOperations.FixedTimeEquals(Derive(password, Convert.FromBase64String(salt), count), Convert.FromBase64String(hash));
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static byte[] Derive(string password, byte[] salt, int iterations) =>
            Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
    }
}
