using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace SoctechERP.API.Services
{
    // Shared by token validation (Program.cs) and token issuance (AuthController) so both always use
    // the same key. The key comes from configuration ("Jwt:Key", e.g. the Jwt__Key environment variable
    // or user-secrets) and must never be committed to the repository.
    public sealed class JwtSigningKey
    {
        private const int MinimumKeyBytes = 32;

        public SymmetricSecurityKey Key { get; }

        private JwtSigningKey(byte[] keyBytes)
        {
            Key = new SymmetricSecurityKey(keyBytes);
        }

        public static JwtSigningKey FromConfiguration(IConfiguration configuration)
        {
            var configured = configuration["Jwt:Key"];

            if (string.IsNullOrWhiteSpace(configured))
            {
                // Without a configured key, sign with a random per-process key: tokens stop being valid
                // when the API restarts, but nobody can forge them.
                Console.WriteLine("--> ADVERTENCIA: Jwt:Key no está configurada. Se usa una clave aleatoria; los tokens se invalidan al reiniciar.");
                return new JwtSigningKey(RandomNumberGenerator.GetBytes(64));
            }

            var keyBytes = Encoding.UTF8.GetBytes(configured);
            if (keyBytes.Length < MinimumKeyBytes)
                throw new InvalidOperationException($"Jwt:Key debe tener al menos {MinimumKeyBytes} bytes.");

            return new JwtSigningKey(keyBytes);
        }
    }
}
