namespace VmManager.Contracts.Models;

public sealed class CreateRdpTicketRequest
{
    /// <summary>Account the session runs as. Only service tokens with canSetOwner may set it.</summary>
    public string? User { get; set; }

    /// <summary>Lifetime in seconds. Defaults to 60, capped at 300.</summary>
    public int? TtlSeconds { get; set; }
}

public sealed class RdpTicketResponse
{
    /// <summary>Login to put into the <c>.rdp</c> file, in the format the RDP proxy expects.</summary>
    public string Username { get; set; } = "";

    /// <summary>One-time password for <see cref="Username"/>. Shown once.</summary>
    public string Ticket { get; set; } = "";

    public DateTimeOffset ExpiresAt { get; set; }
}
