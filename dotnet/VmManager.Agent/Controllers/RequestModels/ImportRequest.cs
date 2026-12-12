namespace VmManager.Agent.Controllers.RequestModels;

public sealed class ImportRequest
{
    public string VersionRef { get; set; } = "";
    public string SafeFileName { get; set; } = "";
    public VmImageVersion? Version { get; set; }
}
