using System.Globalization;

namespace VmManager.Agent.Services.Rdp.WebTunnel;

public static class GuacdContainerCommand
{
    public static List<string> Run(GuacOptions options)
    {
        GuacdContainerOptions container = options.Container;
        return
        [
            "run",
            "-d",
            "--rm",
            "--name",
            container.Name,
            "--network",
            "host",
            "--entrypoint",
            "/opt/guacamole/sbin/guacd",
            container.Image,
            "-b",
            options.Host,
            "-l",
            options.Port.ToString(CultureInfo.InvariantCulture),
            "-L",
            container.LogLevel,
            "-f",
        ];
    }

    public static List<string> IsRunning(GuacdContainerOptions container)
    {
        return ["inspect", "--format", "{{.State.Running}}", container.Name];
    }

    public static List<string> Remove(GuacdContainerOptions container)
    {
        return ["rm", "-f", container.Name];
    }

    public static List<string> Stop(GuacdContainerOptions container)
    {
        return ["stop", "--time", "5", container.Name];
    }
}
