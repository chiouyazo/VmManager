using System.Security.Claims;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using VmManager.Agent.Features.Events;
using VmManager.Agent.Features.Network;
using VmManager.Agent.Features.Rdp;
using VmManager.Agent.Services;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class VmLabelFilterTests
{
    private static readonly Dictionary<string, string> Labels = new Dictionary<string, string>(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ["env"] = "pr-1",
        ["team"] = "qa",
        ["flag"] = "",
    };

    [Theory]
    [InlineData("env=pr-1", true)]
    [InlineData("env=pr-2", false)]
    [InlineData("flag", true)]
    [InlineData("missing", false)]
    [InlineData("ENV=pr-1", true)]
    [InlineData("env=pr-1,team=qa", true)]
    [InlineData("env=pr-1,team=dev", false)]
    public void Matches_evaluates_expressions(string expression, bool expected)
    {
        VmLabelFilter.Parse([expression]).Matches(Labels).Should().Be(expected);
    }

    [Fact]
    public void Parse_multiple_expressions_requires_all()
    {
        VmLabelFilter filter = VmLabelFilter.Parse(["env=pr-1", "team=qa"]);

        filter.Matches(Labels).Should().BeTrue();
        filter.Matches(new Dictionary<string, string> { ["env"] = "pr-1" }).Should().BeFalse();
    }

    [Fact]
    public void Empty_filter_matches_everything()
    {
        VmLabelFilter filter = VmLabelFilter.Parse(null);

        filter.IsEmpty.Should().BeTrue();
        filter.Matches(new Dictionary<string, string>()).Should().BeTrue();
    }
}

public sealed class LabelTextTests
{
    [Fact]
    public void Parse_and_format_round_trip()
    {
        Dictionary<string, string> parsed = LabelText.Parse("a=1, b=2; c");

        parsed
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string>
                {
                    ["a"] = "1",
                    ["b"] = "2",
                    ["c"] = "",
                }
            );
        LabelText.Format(parsed).Should().Be("a=1, b=2, c");
    }

    [Fact]
    public void ParseEndpoints_reads_port_and_protocol()
    {
        List<VmEndpoint> endpoints = LabelText.ParseEndpoints("sql:1433, dns:53/udp");

        endpoints.Should().HaveCount(2);
        endpoints[0]
            .Should()
            .BeEquivalentTo(
                new VmEndpoint
                {
                    Name = "sql",
                    Port = 1433,
                    Protocol = "tcp",
                }
            );
        endpoints[1].Protocol.Should().Be("udp");
    }

    [Theory]
    [InlineData("noport")]
    [InlineData("x:abc")]
    public void ParseEndpoints_rejects_invalid_entries(string text)
    {
        Action act = () => LabelText.ParseEndpoints(text);

        act.Should().Throw<FormatException>();
    }
}

public sealed class RdpFileBuilderTests
{
    [Fact]
    public void Desktop_mode_has_no_shell_or_remoteapp_settings()
    {
        string file = RdpFileBuilder.Build(
            new RdpFileOptions
            {
                Mode = RdpMode.Desktop,
                Address = "host:13389",
                Username = "vm1:alice@x.de",
            }
        );

        file.Should().Contain("full address:s:host:13389\r\n");
        file.Should().Contain("username:s:vm1:alice@x.de\r\n");
        file.Should().Contain("enablecredsspsupport:i:1");
        file.Should().NotContain("alternate shell");
        file.Should().NotContain("remoteapplicationmode");
    }

    [Fact]
    public void Shell_mode_sets_alternate_shell_with_quoted_program_and_arguments()
    {
        string file = RdpFileBuilder.Build(
            new RdpFileOptions
            {
                Mode = RdpMode.Shell,
                Address = "h",
                Username = "u",
                Program = @"C:\Program Files\STEPS\Steps.exe",
                Arguments = "/lang:de",
                WorkingDirectory = @"C:\Program Files\STEPS",
            }
        );

        file.Should()
            .Contain("alternate shell:s:\"C:\\Program Files\\STEPS\\Steps.exe\" /lang:de\r\n");
        file.Should().Contain("shell working directory:s:C:\\Program Files\\STEPS\r\n");
        file.Should().NotContain("remoteapplicationmode");
    }

    [Fact]
    public void RemoteApp_mode_sets_remoteapp_fields()
    {
        string file = RdpFileBuilder.Build(
            new RdpFileOptions
            {
                Mode = RdpMode.RemoteApp,
                Address = "h",
                Username = "u",
                Program = "||steps",
                Arguments = "-x",
                DisplayName = "STEPS",
            }
        );

        file.Should().Contain("remoteapplicationmode:i:1");
        file.Should().Contain("remoteapplicationprogram:s:||steps");
        file.Should().Contain("remoteapplicationname:s:STEPS");
        file.Should().Contain("remoteapplicationcmdline:s:-x");
        file.Should().Contain("disableremoteappcapscheck:i:1");
        file.Should().NotContain("alternate shell");
    }

    [Theory]
    [InlineData(RdpMode.Shell)]
    [InlineData(RdpMode.RemoteApp)]
    public void Program_is_required_for_non_desktop_modes(RdpMode mode)
    {
        Action act = () =>
            RdpFileBuilder.Build(
                new RdpFileOptions
                {
                    Mode = mode,
                    Address = "h",
                    Username = "u",
                }
            );

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Control_characters_are_rejected_to_prevent_setting_injection()
    {
        Action act = () =>
            RdpFileBuilder.Build(
                new RdpFileOptions
                {
                    Mode = RdpMode.Shell,
                    Address = "h",
                    Username = "u",
                    Program = "calc.exe\r\nfull address:s:evil",
                }
            );

        act.Should().Throw<ArgumentException>();
    }
}

public sealed class ShellProfileServiceTests : IDisposable
{
    private readonly TestPaths _paths = new TestPaths();
    private readonly ShellProfileService _service;

    public ShellProfileServiceTests()
    {
        VmOwnershipService ownership = new VmOwnershipService(
            _paths,
            NullLogger<VmOwnershipService>.Instance
        );
        VmSharingService sharing = new VmSharingService(
            _paths,
            NullLogger<VmSharingService>.Instance
        );
        _service = new ShellProfileService(
            new ShellProfileStore(_paths, NullLogger<ShellProfileStore>.Instance),
            new AuthorizationService(ownership, sharing)
        );
    }

    public void Dispose() => _paths.Dispose();

    private static ClaimsPrincipal User(
        string name,
        bool admin = false,
        params string[] permissions
    )
    {
        List<Claim> claims = [new Claim(ClaimTypes.Name, name)];
        if (admin)
            claims.Add(new Claim(ClaimTypes.Role, "Admin"));
        claims.AddRange(permissions.Select(p => new Claim(Permission.PermissionClaimType, p)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private ShellProfile Save(string name, Action<ShellProfile>? configure = null)
    {
        ShellProfile profile = new ShellProfile
        {
            Name = name,
            Mode = RdpMode.Shell,
            Program = "C:\\app.exe",
        };
        configure?.Invoke(profile);
        return _service.Save(profile, true);
    }

    [Fact]
    public void Save_derives_a_slug_id_from_the_name()
    {
        Save("STEPS Client (2025)").Id.Should().Be("steps-client-2025");
    }

    [Fact]
    public void Save_rejects_duplicate_ids_on_create()
    {
        Save("one");

        Action act = () => Save("one");

        act.Should().Throw<ShellProfileException>();
    }

    [Fact]
    public void Save_requires_a_program_for_shell_and_remoteapp()
    {
        Action act = () =>
            _service.Save(new ShellProfile { Name = "x", Mode = RdpMode.RemoteApp }, true);

        act.Should().Throw<ShellProfileException>();
    }

    [Fact]
    public void Save_rejects_control_characters()
    {
        Action act = () => Save("bad", p => p.Arguments = "a\r\nb");

        act.Should().Throw<ShellProfileException>();
    }

    [Fact]
    public void Profile_flagged_for_everyone_is_open_to_everyone()
    {
        ShellProfile profile = Save("open", p => p.Everyone = true);

        _service.IsAllowed(profile, User("bob@x.de")).Should().BeTrue();
    }

    [Fact]
    public void Roles_users_and_permissions_restrict_access()
    {
        ShellProfile adminOnly = Save("admins", p => p.AllowedRoles = ["admin"]);
        ShellProfile alice = Save("alice-only", p => p.AllowedUsers = ["alice@x.de"]);
        ShellProfile perm = Save("perm", p => p.AllowedRoles = ["vm.exec"]);

        _service.IsAllowed(adminOnly, User("bob@x.de")).Should().BeFalse();
        _service.IsAllowed(adminOnly, User("root", admin: true)).Should().BeTrue();
        _service.IsAllowed(alice, User("ALICE@x.de")).Should().BeTrue();
        _service.IsAllowed(alice, User("bob@x.de")).Should().BeFalse();
        _service.IsAllowed(perm, User("bob@x.de")).Should().BeFalse();
        _service.IsAllowed(perm, User("bob@x.de", false, Permission.VmExec)).Should().BeTrue();
    }

    [Fact]
    public void MatchesLabels_requires_all_required_labels_and_the_profile_reference()
    {
        ShellProfile profile = Save(
            "tpl",
            p => p.RequiredLabels = new Dictionary<string, string> { [VmLabels.Template] = "steps" }
        );

        ShellProfileService
            .MatchesLabels(
                profile,
                new Dictionary<string, string> { [VmLabels.Template] = "steps" }
            )
            .Should()
            .BeTrue();
        ShellProfileService
            .MatchesLabels(
                profile,
                new Dictionary<string, string> { [VmLabels.Template] = "other" }
            )
            .Should()
            .BeFalse();
        ShellProfileService
            .MatchesLabels(profile, new Dictionary<string, string>())
            .Should()
            .BeFalse();
        ShellProfileService
            .MatchesLabels(
                profile,
                new Dictionary<string, string>
                {
                    [VmLabels.Template] = "steps",
                    [VmLabels.Profiles] = "someone-else",
                }
            )
            .Should()
            .BeFalse();
        ShellProfileService
            .MatchesLabels(
                profile,
                new Dictionary<string, string>
                {
                    [VmLabels.Template] = "steps",
                    [VmLabels.Profiles] = "x," + profile.Id,
                }
            )
            .Should()
            .BeTrue();
    }

    [Fact]
    public void ListFor_hides_disabled_and_disallowed_profiles()
    {
        Save("visible", p => p.Everyone = true);
        Save("disabled", p => p.Enabled = false);
        Save("admins", p => p.AllowedRoles = ["admin"]);

        List<ShellProfile> listed = _service.ListFor(User("bob@x.de"), null);

        listed.Select(p => p.Id).Should().BeEquivalentTo(["visible"]);
    }
}

public sealed class EventBusTests
{
    private static EventBus NewBus() => new EventBus(TimeProvider.System);

    [Fact]
    public void Publish_assigns_increasing_ids_and_GetSince_filters()
    {
        EventBus bus = NewBus();

        VmEvent first = bus.Publish(new VmEvent { Type = "a" });
        VmEvent second = bus.Publish(new VmEvent { Type = "b" });

        second.Id.Should().BeGreaterThan(first.Id);
        bus.GetSince(first.Id).Should().ContainSingle().Which.Type.Should().Be("b");
        bus.LastId.Should().Be(second.Id);
    }

    [Fact]
    public void Buffer_keeps_only_the_most_recent_events()
    {
        EventBus bus = NewBus();
        for (int i = 0; i < EventBus.Capacity + 50; i++)
            bus.Publish(new VmEvent { Type = "x" });

        bus.GetSince(0).Should().HaveCount(EventBus.Capacity);
    }

    [Fact]
    public async Task StreamAsync_replays_then_delivers_live_events()
    {
        EventBus bus = NewBus();
        bus.Publish(new VmEvent { Type = "old" });
        using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        List<string> seen = [];

        Task reader = Task.Run(async () =>
        {
            await foreach (VmEvent evt in bus.StreamAsync(0, cts.Token))
            {
                seen.Add(evt.Type);
                if (seen.Count == 2)
                    break;
            }
        });

        await Task.Delay(100);
        bus.Publish(new VmEvent { Type = "live" });
        await reader;

        seen.Should().Equal("old", "live");
    }

    [Fact]
    public async Task WaitForAsync_returns_matching_event_or_null_on_timeout()
    {
        EventBus bus = NewBus();

        Task<VmEvent?> match = bus.WaitForAsync(
            e => e.Type == "wanted",
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        await Task.Delay(100);
        bus.Publish(new VmEvent { Type = "other" });
        bus.Publish(new VmEvent { Type = "wanted" });
        VmEvent? found = await match;
        VmEvent? none = await bus.WaitForAsync(
            e => e.Type == "never",
            TimeSpan.FromMilliseconds(200),
            CancellationToken.None
        );

        found.Should().NotBeNull();
        found!.Type.Should().Be("wanted");
        none.Should().BeNull();
    }
}

public sealed class WebhookTests
{
    [Fact]
    public void Sign_matches_a_known_hmac_sha256()
    {
        string signature = WebhookDispatcher.Sign("secret", "body");

        signature
            .Should()
            .Be("sha256=dc46983557fea127b43af721467eb9b3fde2338fe3e14f51952aa8478c13d355");
    }

    [Theory]
    [InlineData("env.", "env.status", true)]
    [InlineData("env.", "vm.state", false)]
    [InlineData("vm.state", "vm.state", true)]
    public void Matches_uses_type_prefixes(string filter, string type, bool expected)
    {
        WebhookSubscription subscription = new WebhookSubscription { Types = [filter] };

        WebhookDispatcher.Matches(subscription, new VmEvent { Type = type }).Should().Be(expected);
    }

    [Fact]
    public void Matches_without_types_accepts_everything()
    {
        WebhookDispatcher
            .Matches(new WebhookSubscription(), new VmEvent { Type = "anything" })
            .Should()
            .BeTrue();
    }
}
