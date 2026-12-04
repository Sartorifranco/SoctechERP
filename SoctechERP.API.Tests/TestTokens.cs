using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.Tokens;

namespace SoctechERP.API.Tests;

/// <summary>
/// Tokens used to specify the authentication boundary.
/// Signing material that appears as a string literal in the API source must be rejected.
/// The key, issuer, and audience the server trusts must come from configuration:
/// Jwt:SigningKey, Jwt:Issuer, and Jwt:Audience.
/// </summary>
public static class TestTokens
{
    public const string ConfiguredSigningKey = "placeholder-signing-key-for-tests-only";
    public const string UnknownSigningKey = "placeholder-unknown-key-must-be-rejected";
    public const string Issuer = "soctech-erp-tests";
    public const string Audience = "soctech-erp-api-tests";
    public const string OutsiderName = "outsider";
    public const string OutsiderRole = "Outsider";

    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromMinutes(60);

    private static readonly Regex GetBytesLiteral = new(
        @"Encoding\.(?:ASCII|UTF8)\.GetBytes\(\s*""(?<key>(?:\\.|[^""\\])*)""\s*\)",
        RegexOptions.Compiled);

    public static IReadOnlyList<string> SourceLiteralSigningKeys()
    {
        var apiDir = FindApiDirectory();
        var keys = new HashSet<string>();
        foreach (var file in Directory.EnumerateFiles(apiDir, "*.cs", SearchOption.AllDirectories))
        {
            if (IsBuildOutput(file))
                continue;

            var source = File.ReadAllText(file);
            foreach (Match match in GetBytesLiteral.Matches(source))
                keys.Add(Regex.Unescape(match.Groups["key"].Value));
        }

        foreach (var file in Directory.EnumerateFiles(apiDir, "appsettings*.json", SearchOption.TopDirectoryOnly))
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            CollectConfiguredSecrets(document.RootElement, keys);
        }

        return keys.ToList();
    }

    private static void CollectConfiguredSecrets(System.Text.Json.JsonElement element, HashSet<string> keys)
    {
        if (element.ValueKind != System.Text.Json.JsonValueKind.Object)
            return;

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String
                && IsSigningMaterialName(property.Name))
            {
                var value = property.Value.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    keys.Add(value);
            }
            else if (property.Value.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                CollectConfiguredSecrets(property.Value, keys);
            }
        }
    }

    private static bool IsSigningMaterialName(string name)
    {
        return name.Contains("SigningKey", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Secret", StringComparison.OrdinalIgnoreCase)
            || name.Equals("JwtKey", StringComparison.OrdinalIgnoreCase);
    }

    public static string Mint(
        string signingKey,
        DateTime expiresUtc,
        string? issuer = null,
        string? audience = null,
        string name = OutsiderName,
        string role = OutsiderRole)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, role),
            }),
            Expires = expiresUtc,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(signingKey)),
                SecurityAlgorithms.HmacSha256Signature),
        };

        if (issuer != null)
            descriptor.Issuer = issuer;
        if (audience != null)
            descriptor.Audience = audience;

        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    public static DateTimeOffset ReadExpiry(string jwt)
    {
        var payload = jwt.Split('.')[1];
        var json = Encoding.UTF8.GetString(Base64UrlDecode(payload));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return DateTimeOffset.FromUnixTimeSeconds(document.RootElement.GetProperty("exp").GetInt64());
    }

    public static string FindApiDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "SoctechERP.API", "Program.cs");
            if (File.Exists(candidate))
                return Path.Combine(current.FullName, "SoctechERP.API");
            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate SoctechERP.API/Program.cs from the test output directory.");
    }

    private static bool IsBuildOutput(string file)
    {
        return file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }

        return Convert.FromBase64String(padded);
    }
}
