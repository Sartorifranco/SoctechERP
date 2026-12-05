using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;

namespace SoctechERP.API.Services
{
    public class UserPasswordService
    {
        private const byte IdentityV3FormatMarker = 0x01;

        private readonly PasswordHasher<User> _hasher = new();
        private readonly string _dummyHash;

        public UserPasswordService()
        {
            _dummyHash = _hasher.HashPassword(new User(), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        }

        public string Hash(User user, string password) => _hasher.HashPassword(user, password);

        // Returns true when the password matches. Rows that still hold a plaintext
        // password (created before hashing) are upgraded to a hash on success.
        public bool Verify(User user, string password, out bool needsRehash)
        {
            needsRehash = false;

            if (!IsHash(user.Password))
            {
                var matches = CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(user.Password ?? string.Empty),
                    Encoding.UTF8.GetBytes(password ?? string.Empty));
                needsRehash = matches;
                return matches;
            }

            var result = _hasher.VerifyHashedPassword(user, user.Password, password ?? string.Empty);
            needsRehash = result == PasswordVerificationResult.SuccessRehashNeeded;
            return result != PasswordVerificationResult.Failed;
        }

        // Spends the same work as a real check so a missing account cannot be told apart by timing.
        public void VerifyAgainstDummy(string password)
        {
            _hasher.VerifyHashedPassword(new User(), _dummyHash, password ?? string.Empty);
        }

        public async Task<int> HashPlaintextPasswordsAsync(AppDbContext context)
        {
            var users = await context.Users.ToListAsync();
            var upgraded = 0;
            foreach (var user in users.Where(u => !IsHash(u.Password)))
            {
                user.Password = Hash(user, user.Password);
                upgraded++;
            }

            if (upgraded > 0) await context.SaveChangesAsync();
            return upgraded;
        }

        private static bool IsHash(string? stored)
        {
            if (string.IsNullOrEmpty(stored)) return false;
            var buffer = new byte[stored.Length];
            return Convert.TryFromBase64String(stored, buffer, out var length)
                && length > 13
                && buffer[0] == IdentityV3FormatMarker;
        }
    }
}
