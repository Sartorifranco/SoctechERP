using System.Text.RegularExpressions;

namespace SoctechERP.API.Tests;

internal static class SecretRedaction
{
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var withoutQuerySecrets = Regex.Replace(
            text,
            @"key=[^&\s""']+",
            "key=REDACTED",
            RegexOptions.IgnoreCase);
        return Regex.Replace(withoutQuerySecrets, @"AIza[0-9A-Za-z\-_]{8,}", "REDACTED");
    }
}
