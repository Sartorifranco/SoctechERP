using Microsoft.AspNetCore.Identity;
using SoctechERP.API.Data;
using SoctechERP.API.Models;

namespace SoctechERP.API.Services
{
    // Users.Password holds only PasswordHasher<User> V3 hashes (salted PBKDF2).
    // Any other value is never accepted as a credential.
    public static class UserPasswords
    {
        private const byte V3FormatMarker = 0x01;
        private const int V3HeaderLength = 13;
        private const int MinSaltLength = 16;
        private const int MinSubkeyLength = 16;

        private static readonly PasswordHasher<User> Hasher = new();
        private static readonly string DummyHash = Hasher.HashPassword(new User(), Guid.NewGuid().ToString("N"));

        public static string Hash(User user, string password) => Hasher.HashPassword(user, password);

        public static PasswordVerificationResult Verify(User? user, string? providedPassword)
        {
            if (user == null || !IsHash(user.Password) || string.IsNullOrEmpty(providedPassword))
            {
                // Spend the same work as a real check so response time does not reveal which usernames exist.
                Hasher.VerifyHashedPassword(new User(), DummyHash, providedPassword ?? string.Empty);
                return PasswordVerificationResult.Failed;
            }

            return Hasher.VerifyHashedPassword(user, user.Password, providedPassword);
        }

        public static bool IsHash(string? stored)
        {
            if (string.IsNullOrEmpty(stored))
            {
                return false;
            }

            var buffer = new byte[stored.Length];
            if (!Convert.TryFromBase64String(stored, buffer, out var length))
            {
                return false;
            }

            if (length < V3HeaderLength + MinSaltLength + MinSubkeyLength || buffer[0] != V3FormatMarker)
            {
                return false;
            }

            var prf = ReadUInt32BigEndian(buffer, 1);
            var iterations = ReadUInt32BigEndian(buffer, 5);
            var saltLength = ReadUInt32BigEndian(buffer, 9);

            return prf <= 2
                && iterations > 0
                && saltLength >= MinSaltLength
                && length - V3HeaderLength - saltLength >= MinSubkeyLength;
        }

        // Rows written before hashing was introduced still hold the submitted secret; replace each with its hash.
        public static int HashLegacyPlaintextPasswords(AppDbContext context)
        {
            var legacyUsers = context.Users.AsEnumerable().Where(u => !IsHash(u.Password)).ToList();
            foreach (var user in legacyUsers)
            {
                user.Password = Hash(user, user.Password);
            }

            if (legacyUsers.Count > 0)
            {
                context.SaveChanges();
            }

            return legacyUsers.Count;
        }

        private static uint ReadUInt32BigEndian(byte[] buffer, int offset) =>
            (uint)(buffer[offset] << 24 | buffer[offset + 1] << 16 | buffer[offset + 2] << 8 | buffer[offset + 3]);
    }
}
