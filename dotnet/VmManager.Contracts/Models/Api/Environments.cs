namespace VmManager.Contracts.Models;

/// <summary>Response of <c>POST /api/environments</c> and the reset and resume endpoints.</summary>
public sealed class EnvironmentProvisionAccepted
{
    public string Key { get; set; } = "";
    public string? TaskId { get; set; }
    public bool Reused { get; set; }
}

public sealed class EnvironmentExtended
{
    public string Key { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
}
