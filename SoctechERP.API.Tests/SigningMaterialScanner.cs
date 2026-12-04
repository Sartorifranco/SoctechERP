using System.Text;
using System.Text.RegularExpressions;

namespace SoctechERP.API.Tests;

/// <summary>
/// Reads signing material from the API source the product compiles.
/// The test never embeds that material; a placeholder is used only when source has none.
/// </summary>
public static class SigningMaterialScanner
{
    public const string AttackerPlaceholderKey = "placeholder-attacker-signing-key-not-a-secret";

    private static readonly Regex KeyLiteral = new(
        @"Encoding\.(?:ASCII|UTF8)\.GetBytes\(\s*""((?:\\.|[^""\\])*)""\s*\)",
        RegexOptions.Compiled);

    private static readonly Regex IssuerLiteral = new(
        @"\b(?:ValidIssuer|Issuer)\s*=\s*""((?:\\.|[^""\\])*)""",
        RegexOptions.Compiled);

    private static readonly Regex AudienceLiteral = new(
        @"\b(?:ValidAudience|Audience)\s*=\s*""((?:\\.|[^""\\])*)""",
        RegexOptions.Compiled);

    public static string FindApiDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "SoctechERP.API", "Program.cs");
            if (File.Exists(candidate))
                return Path.Combine(dir.FullName, "SoctechERP.API");
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate SoctechERP.API/Program.cs from the test output directory.");
    }

    public static IReadOnlyList<byte[]> SigningKeys(string apiDirectory)
    {
        var keys = new List<byte[]>();
        foreach (var file in SourceFiles(apiDirectory))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in KeyLiteral.Matches(text))
            {
                var literal = Unescape(match.Groups[1].Value);
                if (literal.Length == 0)
                    continue;
                var bytes = Encoding.ASCII.GetBytes(literal);
                if (!keys.Any(existing => existing.AsSpan().SequenceEqual(bytes)))
                    keys.Add(bytes);
            }
        }

        return keys;
    }

    public static IReadOnlyList<string> Issuers(string apiDirectory) =>
        Quoted(apiDirectory, IssuerLiteral);

    public static IReadOnlyList<string> Audiences(string apiDirectory) =>
        Quoted(apiDirectory, AudienceLiteral);

    public static string AuthControllerSource(string apiDirectory) =>
        File.ReadAllText(Path.Combine(apiDirectory, "Controllers", "AuthController.cs"));

    private static IReadOnlyList<string> Quoted(string apiDirectory, Regex pattern)
    {
        var values = new List<string>();
        foreach (var file in SourceFiles(apiDirectory))
        {
            foreach (Match match in pattern.Matches(File.ReadAllText(file)))
            {
                var literal = Unescape(match.Groups[1].Value);
                if (literal.Length > 0 && !values.Contains(literal))
                    values.Add(literal);
            }
        }

        return values;
    }

    private static IEnumerable<string> SourceFiles(string apiDirectory)
    {
        return Directory.EnumerateFiles(apiDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
                !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"));
    }

    private static string Unescape(string value) =>
        value.Replace("\\\"", "\"").Replace("\\\\", "\\");
}
