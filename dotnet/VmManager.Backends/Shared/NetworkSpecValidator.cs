using System.Text.RegularExpressions;
using VmManager.Contracts.Models;

namespace VmManager.Backends.Shared;

/// <summary>Validates NIC specs before they are rendered into a hypervisor config string.</summary>
public static partial class NetworkSpecValidator
{
    public const int MaxVlan = 4094;

    public static readonly string[] AllowedModels =
    [
        "e1000",
        "e1000e",
        "virtio",
        "rtl8139",
        "vmxnet3",
    ];

    /// <summary>Checks syntax and limits that must hold for everybody, admins included.</summary>
    public static string? ValidateFormat(IReadOnlyList<VmNetworkSpec>? specs, int maxNics)
    {
        if (specs == null || specs.Count == 0)
            return null;
        if (specs.Count > Math.Max(1, maxNics))
            return $"At most {Math.Max(1, maxNics)} network adapters are allowed.";

        foreach (VmNetworkSpec spec in specs)
        {
            if (spec == null)
                return "Network adapter entry is missing.";

            string model = string.IsNullOrWhiteSpace(spec.Model) ? "e1000e" : spec.Model.Trim();
            if (!AllowedModels.Contains(model, StringComparer.OrdinalIgnoreCase))
                return $"Network model '{spec.Model}' is not supported. Use one of: {string.Join(", ", AllowedModels)}.";

            string bridge = (spec.Bridge ?? "").Trim();
            if (bridge.Length > 0 && !BridgePattern().IsMatch(bridge))
                return $"Invalid bridge name '{spec.Bridge}'.";

            if (spec.VlanTag is < 0 or > MaxVlan)
                return $"VLAN tag must be between 0 and {MaxVlan}.";
        }
        return null;
    }

    /// <summary>Checks the bridge allowlist for callers that are not privileged.</summary>
    public static string? ValidatePolicy(
        IReadOnlyList<VmNetworkSpec>? specs,
        SecuritySettings security,
        string defaultBridge,
        bool privileged
    )
    {
        ArgumentNullException.ThrowIfNull(security);
        string? format = ValidateFormat(specs, security.MaxNicCount);
        if (format != null || privileged || specs == null)
            return format;

        List<string> allowed =
        [
            .. security.AllowedBridges.Where(b => !string.IsNullOrWhiteSpace(b)),
        ];
        if (allowed.Count == 0 && !string.IsNullOrWhiteSpace(defaultBridge))
            allowed.Add(defaultBridge);

        foreach (VmNetworkSpec spec in specs)
        {
            string bridge = (spec.Bridge ?? "").Trim();
            if (bridge.Length == 0)
                continue;
            if (!allowed.Contains(bridge, StringComparer.OrdinalIgnoreCase))
                return $"Bridge '{bridge}' is not allowed.";
        }
        return null;
    }

    public static string NormalizeModel(string? model) =>
        string.IsNullOrWhiteSpace(model)
            ? "e1000e"
            : AllowedModels.First(m =>
                string.Equals(m, model.Trim(), StringComparison.OrdinalIgnoreCase)
            );

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,14}$")]
    private static partial Regex BridgePattern();
}
