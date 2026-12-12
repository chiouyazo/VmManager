using FluentAssertions;
using Microsoft.Extensions.Configuration;
using VmManager.Agent.Services.Rdp.WebTunnel;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Routing;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class GuacOptionsTests
{
    private static GuacOptions Bind(Dictionary<string, string?> values)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        return configuration.GetSection(GuacOptions.SectionName).Get<GuacOptions>()
            ?? new GuacOptions();
    }

    [Fact]
    public void Defaults_AreDisabledWithALoopbackGuacdAndNoAutomation()
    {
        GuacOptions options = new GuacOptions();

        options.Mode.Should().Be(GuacdMode.Disabled);
        options.Host.Should().Be("127.0.0.1");
        options.Port.Should().Be(4822);
        options.MaxSharesPerSession.Should().Be(5);
        options.AuthorizationRecheckSeconds.Should().Be(30);
        options.IdleTimeoutMinutes.Should().Be(0);
        options.MaxSessionsPerVm.Should().Be(0);
        options.MaxSessionsPerUser.Should().Be(0);
        options.Profiles.Should().BeEmpty();
        options.HostOverrides.Should().BeEmpty();
    }

    [Fact]
    public void Bind_ReadsModeContainerSettingsAndHostOverrides()
    {
        GuacOptions options = Bind(
            new Dictionary<string, string?>
            {
                ["VmManager:Guacd:Mode"] = "Container",
                ["VmManager:Guacd:Port"] = "4900",
                ["VmManager:Guacd:Container:Runtime"] = "docker",
                ["VmManager:Guacd:HostOverrides:DemoSystem"] = "172.16.10.118",
            }
        );

        options.Mode.Should().Be(GuacdMode.Container);
        options.Port.Should().Be(4900);
        options.Container.Runtime.Should().Be("docker");
        options.HostOverrides["demosystem"].Should().Be("172.16.10.118");
    }

    [Fact]
    public void Bind_ReadsProfilesWithTheirLaunchMode()
    {
        GuacOptions options = Bind(
            new Dictionary<string, string?>
            {
                ["VmManager:Guacd:Profiles:edge:Mode"] = "RemoteApp",
                ["VmManager:Guacd:Profiles:edge:Program"] = "msedge.exe",
                ["VmManager:Guacd:Profiles:shell:Mode"] = "Shell",
                ["VmManager:Guacd:Profiles:shell:Program"] = "cmd.exe",
            }
        );

        options.Profiles["EDGE"].Mode.Should().Be(LaunchMode.RemoteApp);
        options.Profiles["edge"].Program.Should().Be("msedge.exe");
        options.Profiles["shell"].Mode.Should().Be(LaunchMode.Shell);
    }
}
