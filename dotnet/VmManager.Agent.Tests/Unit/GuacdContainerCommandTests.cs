using FluentAssertions;
using VmManager.Agent.Services.Rdp.WebTunnel;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class GuacdContainerCommandTests
{
    [Fact]
    public void Run_BindsConfiguredAddressAndPortAndOverridesTheEntrypoint()
    {
        GuacOptions options = new GuacOptions { Host = "127.0.0.1", Port = 4900 };

        List<string> arguments = GuacdContainerCommand.Run(options);

        arguments
            .Should()
            .ContainInConsecutiveOrder(
                "--entrypoint",
                "/opt/guacamole/sbin/guacd",
                options.Container.Image,
                "-b",
                "127.0.0.1",
                "-l",
                "4900"
            );
    }

    [Fact]
    public void Run_UsesTheConfiguredContainerNameAndHostNetwork()
    {
        GuacOptions options = new GuacOptions();
        options.Container.Name = "custom-guacd";

        List<string> arguments = GuacdContainerCommand.Run(options);

        arguments.Should().ContainInConsecutiveOrder("--name", "custom-guacd");
        arguments.Should().ContainInConsecutiveOrder("--network", "host");
    }

    [Fact]
    public void Run_KeepsValuesWithSpacesAsSingleArguments()
    {
        GuacOptions options = new GuacOptions();
        options.Container.Image = "registry.local/guacd image";

        List<string> arguments = GuacdContainerCommand.Run(options);

        arguments.Should().Contain("registry.local/guacd image");
    }

    [Fact]
    public void Inspect_Remove_And_Stop_TargetTheConfiguredContainer()
    {
        GuacdContainerOptions container = new GuacdContainerOptions { Name = "c1" };

        GuacdContainerCommand.IsRunning(container).Should().EndWith("c1");
        GuacdContainerCommand.Remove(container).Should().Equal("rm", "-f", "c1");
        GuacdContainerCommand.Stop(container).Should().EndWith("c1");
    }
}
