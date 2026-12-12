using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Routing;

namespace VmManager.Agent.Services.Rdp.WebTunnel;

public sealed class GuacProfileOptions
{
    public LaunchMode Mode { get; set; } = LaunchMode.RemoteApp;

    public string Program { get; set; } = "";

    public string WorkingDirectory { get; set; } = "";

    public string Arguments { get; set; } = "";
}
