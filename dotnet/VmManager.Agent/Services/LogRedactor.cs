using System.Text.RegularExpressions;

namespace VmManager.Agent.Services;

public static partial class LogRedactor
{
    public const string Mask = "***";

    public static string Redact(string? text, params string?[] knownSecrets)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";

        string result = text;
        foreach (string? secret in knownSecrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
                result = result.Replace(secret, Mask, StringComparison.Ordinal);
        }

        result = KeyValuePattern().Replace(result, "$1$2" + Mask);
        return BearerPattern().Replace(result, "$1" + Mask);
    }

    [GeneratedRegex(
        @"(?i)\b(password|passwd|pwd|secret|token|api[-_]?key|access[-_]?key)(\s*[=:]\s*)(?!\*\*\*)(""[^""]*""|'[^']*'|\S+)"
    )]
    private static partial Regex KeyValuePattern();

    [GeneratedRegex(@"(?i)\b(bearer\s+)[A-Za-z0-9._\-~+/=]+")]
    private static partial Regex BearerPattern();
}
