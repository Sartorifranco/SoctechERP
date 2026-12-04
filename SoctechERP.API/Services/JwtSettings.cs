using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace SoctechERP.API.Services
{
    // The signing key must come from a secret store (environment variable Jwt__Key, user-secrets
    // in development, or the host's secret manager). It is never read from source or appsettings.json.
    public sealed class JwtSettings
    {
        public const string SectionName = "Jwt";
        private const int MinimumKeyBytes = 32;

        public string Issuer { get; }
        public string Audience { get; }
        public SymmetricSecurityKey SigningKey { get; }

        private JwtSettings(string issuer, string audience, SymmetricSecurityKey signingKey)
        {
            Issuer = issuer;
            Audience = audience;
            SigningKey = signingKey;
        }

        public static JwtSettings FromConfiguration(IConfiguration configuration)
        {
            var section = configuration.GetSection(SectionName);
            var key = section["Key"];
            var issuer = section["Issuer"];
            var audience = section["Audience"];

            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException(
                    $"Missing JWT signing key. Set '{SectionName}:Key' through a secret store (for example the environment variable '{SectionName}__Key').");
            if (Encoding.UTF8.GetByteCount(key) < MinimumKeyBytes)
                throw new InvalidOperationException(
                    $"The JWT signing key '{SectionName}:Key' must be at least {MinimumKeyBytes} bytes long.");
            if (string.IsNullOrWhiteSpace(issuer))
                throw new InvalidOperationException($"Missing JWT issuer. Set '{SectionName}:Issuer'.");
            if (string.IsNullOrWhiteSpace(audience))
                throw new InvalidOperationException($"Missing JWT audience. Set '{SectionName}:Audience'.");

            return new JwtSettings(issuer, audience, new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)));
        }

        public TokenValidationParameters CreateValidationParameters() => new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = SigningKey,
            ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
            RequireSignedTokens = true,
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    }
}
