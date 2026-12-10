using System.Text.Json.Serialization;

namespace VmManager.Contracts.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RdpMode
{
    /// <summary>Full desktop session through the agent's RDP proxy.</summary>
    Desktop,

    /// <summary>Seamless RemoteApp window (needs the RDS role on the guest).</summary>
    RemoteApp,

    /// <summary>Only the configured program starts (<c>alternate shell</c>), no desktop.</summary>
    Shell,
}

/// <summary>
/// An admin-defined way to open a VM over RDP. Users only see profiles whose roles and
/// label requirements match them and the VM.
/// </summary>
public sealed class ShellProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public RdpMode Mode { get; set; } = RdpMode.Shell;
    public string Program { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";

    /// <summary>
    /// Who may use the profile. Entries are <c>admin</c>, <c>user</c> or a permission string.
    /// Empty together with <see cref="AllowedUsers"/> allows nobody but admins unless <see cref="Everyone"/> is set.
    /// </summary>
    public List<string> AllowedRoles { get; set; } = [];

    public List<string> AllowedUsers { get; set; } = [];

    public bool Everyone { get; set; }

    /// <summary>The VM must carry all of these labels (for example <c>vmm.template=steps-2025</c> or <c>vmm.pool=ci</c>).</summary>
    public Dictionary<string, string> RequiredLabels { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public bool Enabled { get; set; } = true;
}
