using System.Security.Cryptography;
using System.Text;

namespace SoctechERP.API.Security
{
    public static class JwtSigningKey
    {
        public const string ConfigurationKey = "Jwt:Key";
        private const int MinimumKeyBytes = 32;

        private static readonly Lazy<byte[]> EphemeralKey = new(() => RandomNumberGenerator.GetBytes(64));

        public static bool IsConfigured(IConfiguration configuration) =>
            !string.IsNullOrWhiteSpace(configuration[ConfigurationKey]);

        // Sin "Jwt:Key" configurada se usa una clave aleatoria por proceso: los tokens
        // dejan de valer al reiniciar, pero nadie puede firmarlos desde afuera.
        public static byte[] Get(IConfiguration configuration)
        {
            var configured = configuration[ConfigurationKey];
            if (string.IsNullOrWhiteSpace(configured)) return EphemeralKey.Value;

            var bytes = Encoding.UTF8.GetBytes(configured);
            if (bytes.Length < MinimumKeyBytes)
                throw new InvalidOperationException($"{ConfigurationKey} debe tener al menos {MinimumKeyBytes} bytes.");
            return bytes;
        }
    }
}
