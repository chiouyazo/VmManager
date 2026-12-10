namespace VmManager.Agent.Features.Network;

/// <summary>Converts labels and endpoints to and from the compact text forms used in the UI.</summary>
public static class LabelText
{
    public static Dictionary<string, string> Parse(string? text)
    {
        Dictionary<string, string> labels = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (
            string part in (text ?? "").Split(
                [',', '\n', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            int eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
                labels[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            else
                labels[part] = "";
        }
        return labels;
    }

    public static string Format(IEnumerable<KeyValuePair<string, string>> labels) =>
        string.Join(
            ", ",
            labels.Select(kv => kv.Value.Length == 0 ? kv.Key : $"{kv.Key}={kv.Value}")
        );

    /// <summary>Parses <c>name:port</c> or <c>name:port/protocol</c> entries.</summary>
    public static List<VmEndpoint> ParseEndpoints(string? text)
    {
        List<VmEndpoint> endpoints = [];
        foreach (
            string part in (text ?? "").Split(
                [',', '\n', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            int colon = part.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
                throw new FormatException($"'{part}' is not name:port.");

            string rest = part[(colon + 1)..];
            string protocol = "tcp";
            int slash = rest.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0)
            {
                protocol = rest[(slash + 1)..];
                rest = rest[..slash];
            }
            if (!int.TryParse(rest, out int port))
                throw new FormatException($"'{part}' has an invalid port.");

            endpoints.Add(
                new VmEndpoint
                {
                    Name = part[..colon].Trim(),
                    Port = port,
                    Protocol = protocol,
                }
            );
        }
        return endpoints;
    }

    public static string FormatEndpoints(IEnumerable<VmEndpoint> endpoints) =>
        string.Join(", ", endpoints.Select(e => $"{e.Name}:{e.Port}/{e.Protocol}"));
}
