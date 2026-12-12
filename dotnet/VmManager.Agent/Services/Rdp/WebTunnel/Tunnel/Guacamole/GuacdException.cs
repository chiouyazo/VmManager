namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Guacamole;

public sealed class GuacdException : Exception
{
    public GuacdException(string message, string status)
        : base(message)
    {
        Status = status;
    }

    public string Status { get; }
}
