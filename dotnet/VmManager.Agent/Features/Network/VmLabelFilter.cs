namespace VmManager.Agent.Features.Network;

/// <summary>Parses <c>label=key=value</c> / <c>label=key</c> query expressions and matches them against labels.</summary>
public sealed class VmLabelFilter
{
    private readonly List<(string Key, string? Value)> _terms;

    private VmLabelFilter(List<(string Key, string? Value)> terms)
    {
        _terms = terms;
    }

    public bool IsEmpty => _terms.Count == 0;

    public static VmLabelFilter Parse(IEnumerable<string>? expressions)
    {
        List<(string Key, string? Value)> terms = [];
        foreach (string raw in expressions ?? [])
        {
            foreach (
                string part in raw.Split(
                    ',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
            )
            {
                int eq = part.IndexOf('=', StringComparison.Ordinal);
                if (eq < 0)
                    terms.Add((part, null));
                else if (eq > 0)
                    terms.Add((part[..eq].Trim(), part[(eq + 1)..].Trim()));
            }
        }
        return new VmLabelFilter(terms);
    }

    public bool Matches(IReadOnlyDictionary<string, string> labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        foreach ((string key, string? value) in _terms)
        {
            string? found = labels
                .FirstOrDefault(kv =>
                    string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)
                )
                .Value;
            bool exists = labels.Keys.Any(k =>
                string.Equals(k, key, StringComparison.OrdinalIgnoreCase)
            );
            if (!exists)
                return false;
            if (value != null && !string.Equals(found, value, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
