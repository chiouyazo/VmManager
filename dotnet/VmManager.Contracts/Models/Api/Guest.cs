using System.Text.Json.Serialization;

namespace VmManager.Contracts.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GuestExecStatus
{
    Running,
    Completed,
    Failed,
    TimedOut,
    Cancelled,
}

public sealed class GuestRunAs
{
    /// <summary>Alternate guest credentials used to log in instead of the VM's default ones.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>Runs the script as NT AUTHORITY\SYSTEM through a one-shot scheduled task (Windows guests).</summary>
    public bool System { get; set; }
}

public sealed class GuestExecRequest
{
    /// <summary>Script text. Mutually exclusive with <see cref="Command"/>.</summary>
    public string? Script { get; set; }

    public string? Command { get; set; }
    public List<string> Arguments { get; set; } = [];

    /// <summary><c>powershell</c> (default) or <c>cmd</c>.</summary>
    public string Shell { get; set; } = "powershell";

    public Dictionary<string, string> Environment { get; set; } = [];
    public string? WorkingDirectory { get; set; }
    public int TimeoutSeconds { get; set; } = 600;
    public GuestRunAs? RunAs { get; set; }

    /// <summary><c>auto</c>, <c>winrm</c> or <c>qga</c> (QEMU guest agent, Proxmox only).</summary>
    public string Transport { get; set; } = "auto";

    /// <summary>When true the call blocks (up to <see cref="WaitSeconds"/>) and returns the result.</summary>
    public bool Wait { get; set; }

    public int WaitSeconds { get; set; } = 60;
}

public sealed class GuestExecInfo
{
    public string Id { get; set; } = "";
    public string VmName { get; set; } = "";
    public GuestExecStatus Status { get; set; }
    public int? ExitCode { get; set; }
    public string Transport { get; set; } = "";
    public string Owner { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public long OutputLength { get; set; }
    public string? Error { get; set; }

    /// <summary>Filled only for <c>wait=true</c> calls that finished in time.</summary>
    public GuestExecOutput? Output { get; set; }
}

public sealed class GuestExecOutput
{
    public string Id { get; set; } = "";
    public GuestExecStatus Status { get; set; }
    public int? ExitCode { get; set; }
    public long Offset { get; set; }
    public long NextOffset { get; set; }
    public string Text { get; set; } = "";
    public bool Complete { get; set; }
    public bool Truncated { get; set; }
}

public sealed class GuestFileInfo
{
    public string Path { get; set; } = "";
    public bool Exists { get; set; }
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public DateTime? LastWriteUtc { get; set; }
}

public sealed class VmReadyInfo
{
    public string VmName { get; set; } = "";
    public string State { get; set; } = "";
    public bool Running { get; set; }
    public string? IpAddress { get; set; }
    public bool RdpReachable { get; set; }
    public bool WinRmReachable { get; set; }
    public bool GuestAgentAvailable { get; set; }

    /// <summary>True when the VM runs, has an IP and a guest control channel is reachable.</summary>
    public bool Ready { get; set; }

    public string? Message { get; set; }
}
