namespace VmManager.Contracts.Models;

public class EnvironmentProvisionSpec
{
    public string ScriptBase64 { get; set; } = "";

    public Dictionary<string, string> Files { get; set; } = new Dictionary<string, string>();

    /// <summary>Binary files to place in the guest: guest path (absolute, or relative to the guest provision directory) to base64 content.</summary>
    public Dictionary<string, string> BinaryFiles { get; set; } = new Dictionary<string, string>();

    public int TimeoutSeconds { get; set; } = 1800;
    public ProvisionFailureBehavior OnFailure { get; set; } = ProvisionFailureBehavior.Keep;
}
