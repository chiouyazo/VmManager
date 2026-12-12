namespace VmManager.Agent.Services.Rdp.WebTunnel;

public sealed class GuacdContainerOptions
{
    public string Runtime { get; set; } = "podman";

    public string Image { get; set; } = "docker.io/guacamole/guacd:1.6.0";

    public string Name { get; set; } = "vmm-guacd";

    public string LogLevel { get; set; } = "info";
}
