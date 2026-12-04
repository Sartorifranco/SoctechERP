using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace SoctechERP.API.Services
{
    // Bound from the "Jwt" configuration section. SigningKey must come from a secret source
    // (environment variable Jwt__SigningKey, user-secrets, or a vault provider), never from appsettings.
    public class JwtSettings
    {
        public const string SectionName = "Jwt";
        public const int MinimumKeyBytes = 32;
        public const int MaximumTokenLifetimeMinutes = 60;

        public string SigningKey { get; set; } = string.Empty;
        public string Issuer { get; set; } = string.Empty;
        public string Audience { get; set; } = string.Empty;
        public int TokenLifetimeMinutes { get; set; } = MaximumTokenLifetimeMinutes;

        public TimeSpan TokenLifetime => TimeSpan.FromMinutes(TokenLifetimeMinutes);

        public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

        public bool IsValid(out string error)
        {
            if (string.IsNullOrWhiteSpace(SigningKey) || Encoding.UTF8.GetByteCount(SigningKey) < MinimumKeyBytes)
            {
                error = $"Jwt:SigningKey must be provided from a secret source and be at least {MinimumKeyBytes} bytes.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(Issuer) || string.IsNullOrWhiteSpace(Audience))
            {
                error = "Jwt:Issuer and Jwt:Audience must be configured.";
                return false;
            }
            if (TokenLifetimeMinutes < 1 || TokenLifetimeMinutes > MaximumTokenLifetimeMinutes)
            {
                error = $"Jwt:TokenLifetimeMinutes must be between 1 and {MaximumTokenLifetimeMinutes}.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        public SymmetricSecurityKey CreateSecurityKey() => new(Encoding.UTF8.GetBytes(SigningKey));

        public SigningCredentials CreateSigningCredentials() =>
            new(CreateSecurityKey(), SecurityAlgorithms.HmacSha256);

        public TokenValidationParameters CreateValidationParameters()
        {
            var maxLifetime = TokenLifetime;
            return new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = CreateSecurityKey(),
                RequireSignedTokens = true,
                ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ClockSkew = ClockSkew,
                // Replaces the default lifetime check so tokens minted with a longer lifetime than the
                // server would issue are refused even when correctly signed.
                LifetimeValidator = (notBefore, expires, _, parameters) =>
                {
                    if (expires is null)
                        return false;

                    var now = DateTime.UtcNow;
                    var skew = parameters.ClockSkew;
                    if (notBefore is { } nbf && nbf.ToUniversalTime() > now + skew)
                        return false;

                    var exp = expires.Value.ToUniversalTime();
                    return exp >= now - skew && exp <= now + maxLifetime + skew;
                }
            };
        }
    }
}
