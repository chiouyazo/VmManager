namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Routing;

public sealed record LaunchProfile(
    string Name,
    LaunchMode Mode,
    string Program,
    string WorkingDirectory,
    string Arguments
);
