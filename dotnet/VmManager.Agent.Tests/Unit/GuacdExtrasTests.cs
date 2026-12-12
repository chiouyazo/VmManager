using FluentAssertions;
using VmManager.Agent.Services.Rdp.WebTunnel;
using VmManager.Agent.Services.Rdp.WebTunnel.Models;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class GuacdExtrasTests
{
    private static readonly DateTimeOffset Now = new DateTimeOffset(
        2026,
        12,
        12,
        10,
        0,
        0,
        TimeSpan.Zero
    );

    [Fact]
    public void Apply_PlacesTheDriveDirectlyUnderTheConfiguredRoot()
    {
        Dictionary<string, string> parameters = new Dictionary<string, string>();
        GuacOptions options = new GuacOptions { DrivePathRoot = "/var/guac/" };

        GuacdExtras.Apply(parameters, new VmTarget(), "Demo.System", Now, options);

        parameters["drive-path"].Should().StartWith("/var/guac/vmm-drive-Demo_System-");
        parameters["enable-drive"].Should().Be("true");
    }

    [Fact]
    public void Apply_DisablesTransfersForReadOnlyTargets()
    {
        Dictionary<string, string> parameters = new Dictionary<string, string>();

        GuacdExtras.Apply(
            parameters,
            new VmTarget { ReadOnly = true },
            "vm",
            Now,
            new GuacOptions()
        );

        parameters["disable-upload"].Should().Be("true");
        parameters["disable-download"].Should().Be("true");
    }

    [Fact]
    public void Apply_OmitsDriveAndRecordingWhenBothAreOff()
    {
        Dictionary<string, string> parameters = new Dictionary<string, string>();

        GuacdExtras.Apply(
            parameters,
            new VmTarget { EnableDrive = false, Recording = false },
            "vm",
            Now,
            new GuacOptions()
        );

        parameters.Should().BeEmpty();
    }

    [Fact]
    public void Apply_GivesNamesThatSanitizeToTheSameSegmentDifferentDriveDirectories()
    {
        Dictionary<string, string> first = new Dictionary<string, string>();
        Dictionary<string, string> second = new Dictionary<string, string>();
        GuacOptions options = new GuacOptions();

        GuacdExtras.Apply(first, new VmTarget(), "a.b", Now, options);
        GuacdExtras.Apply(second, new VmTarget(), "a_b", Now, options);

        first["drive-path"].Should().NotBe(second["drive-path"]);
    }

    [Fact]
    public void UniqueSegment_IgnoresTheCaseOfTheVmNameInItsSuffix()
    {
        GuacdExtras
            .UniqueSegment("Demo")[^8..]
            .Should()
            .Be(GuacdExtras.UniqueSegment("DEMO")[^8..]);
    }

    [Fact]
    public void Apply_NamesTwoRecordingsOfTheSameInstantDifferently()
    {
        VmTarget target = new VmTarget { EnableDrive = false, Recording = true };
        Dictionary<string, string> first = new Dictionary<string, string>();
        Dictionary<string, string> second = new Dictionary<string, string>();

        GuacdExtras.Apply(first, target, "vm", Now, new GuacOptions());
        GuacdExtras.Apply(second, target, "vm", Now, new GuacOptions());

        first["recording-name"].Should().NotBe(second["recording-name"]);
    }

    [Fact]
    public void Apply_NamesRecordingsAfterTheVmAndTime()
    {
        Dictionary<string, string> parameters = new Dictionary<string, string>();
        GuacOptions options = new GuacOptions { RecordingPathRoot = "/rec" };

        GuacdExtras.Apply(
            parameters,
            new VmTarget { EnableDrive = false, Recording = true },
            "vm",
            Now,
            options
        );

        parameters["recording-path"].Should().Be("/rec");
        parameters["recording-name"]
            .Should()
            .MatchRegex("^vm-[0-9a-f]{8}-20261212-100000000-[0-9a-f]{6}$");
    }
}
