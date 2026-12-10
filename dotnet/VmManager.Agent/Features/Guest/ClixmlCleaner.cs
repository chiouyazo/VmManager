using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VmManager.Agent.Features.Guest;

/// <summary>Turns PowerShell CLIXML error streams into readable text and drops progress records.</summary>
public static partial class ClixmlCleaner
{
    public const string Marker = "#< CLIXML";

    public static bool ContainsClixml(string? text) =>
        !string.IsNullOrEmpty(text)
        && (
            text.Contains(Marker, StringComparison.Ordinal)
            || text.Contains("<Objs ", StringComparison.Ordinal)
        );

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsClixml(text))
            return text ?? "";

        string withoutHeader = text.Replace(Marker, "", StringComparison.Ordinal);
        string result = ObjsPattern()
            .Replace(
                withoutHeader,
                match =>
                {
                    StringBuilder errors = new StringBuilder();
                    foreach (
                        Match s in StringPattern()
                            .Matches(match.Value)
                            .Where(m =>
                                m.Groups["stream"]
                                    .Value.Equals("Error", StringComparison.OrdinalIgnoreCase)
                            )
                    )
                        errors.Append(Decode(s.Groups["text"].Value));
                    return errors.ToString();
                }
            );
        return result.Trim('\r', '\n', ' ').Length == 0 ? "" : result.TrimStart('\r', '\n');
    }

    public static string Decode(string xmlText)
    {
        string unescaped = System.Net.WebUtility.HtmlDecode(xmlText);
        return HexEscape()
            .Replace(
                unescaped,
                m =>
                    (
                        (char)
                            int.Parse(
                                m.Groups[1].Value,
                                NumberStyles.HexNumber,
                                CultureInfo.InvariantCulture
                            )
                    ).ToString()
            );
    }

    [GeneratedRegex(@"<Objs\b.*?</Objs>", RegexOptions.Singleline)]
    private static partial Regex ObjsPattern();

    [GeneratedRegex(@"<S S=""(?<stream>[^""]*)"">(?<text>.*?)</S>", RegexOptions.Singleline)]
    private static partial Regex StringPattern();

    [GeneratedRegex(@"_x([0-9A-Fa-f]{4})_")]
    private static partial Regex HexEscape();
}
