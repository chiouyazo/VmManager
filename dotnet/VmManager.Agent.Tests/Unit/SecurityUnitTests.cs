using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using VmManager.Agent.Auth;
using VmManager.Agent.Endpoints;
using VmManager.Agent.Features.Guest;
using VmManager.Agent.Services;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Backends.Shared;
using VmManager.Catalog.Shared;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class GuestNetworkPolicyTests
{
    private static readonly SecuritySettings Defaults = new SecuritySettings();

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.5", true)]
    [InlineData("192.168.122.10", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::5", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("not-an-ip", false)]
    [InlineData("", false)]
    public void Default_policy_only_allows_private_guest_ranges(string host, bool allowed)
    {
        GuestNetworkPolicy.IsAllowed(host, Defaults, out _).Should().Be(allowed);
    }

    [Fact]
    public void Custom_subnets_replace_the_defaults()
    {
        SecuritySettings custom = new SecuritySettings { AllowedGuestSubnets = ["203.0.113.0/24"] };

        GuestNetworkPolicy.IsAllowed("203.0.113.9", custom, out _).Should().BeTrue();
        GuestNetworkPolicy.IsAllowed("10.0.0.1", custom, out _).Should().BeFalse();
    }

    [Fact]
    public void Loopback_requires_the_explicit_flag_and_link_local_never_passes()
    {
        SecuritySettings loopback = new SecuritySettings { AllowLoopbackGuests = true };

        GuestNetworkPolicy.IsAllowed("127.0.0.1", loopback, out _).Should().BeTrue();
        GuestNetworkPolicy.IsAllowed("169.254.1.1", loopback, out _).Should().BeFalse();
    }

    [Fact]
    public void WinRmClient_never_builds_credentials_for_a_rejected_address()
    {
        Action act = () => new WinRmClient("8.8.8.8", "admin", "secret", new SecuritySettings());

        act.Should().Throw<GuestAddressRejectedException>();
    }

    [Fact]
    public void WinRmClient_rejects_negotiate_over_plain_http()
    {
        SecuritySettings settings = new SecuritySettings
        {
            WinRmAuthentication = SecuritySettings.AuthenticationNegotiate,
        };

        Action act = () => new WinRmClient("10.0.0.5", "admin", "secret", settings);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void WinRmClient_accepts_private_addresses_and_https()
    {
        SecuritySettings settings = new SecuritySettings
        {
            WinRmUseHttps = true,
            WinRmAuthentication = SecuritySettings.AuthenticationNegotiate,
        };

        using WinRmClient client = new WinRmClient("10.0.0.5", "DOM\\admin", "secret", settings);

        client.Should().NotBeNull();
    }

    [Fact]
    public void WinRm_responses_with_a_doctype_are_refused()
    {
        string xml = "<!DOCTYPE a [<!ENTITY x \"boom\">]><a>&x;</a>";

        Action act = () => WinRmClient.ParseSecure(xml);

        act.Should().Throw<System.Xml.XmlException>();
    }

    [Fact]
    public void WinRm_responses_parse_normally()
    {
        WinRmClient.ParseSecure("<a><b>1</b></a>").Root!.Name.LocalName.Should().Be("a");
    }
}

public sealed class NetworkSpecValidatorTests
{
    private static VmNetworkSpec Nic(
        string bridge = "vmbr0",
        string model = "e1000e",
        int vlan = 0
    ) =>
        new VmNetworkSpec
        {
            Bridge = bridge,
            Model = model,
            VlanTag = vlan,
        };

    [Theory]
    [InlineData("vmbr0,firewall=0")]
    [InlineData("vmbr0=1")]
    [InlineData("vm br")]
    [InlineData("")]
    public void Bridge_names_with_separators_are_rejected(string bridge)
    {
        string? error = NetworkSpecValidator.ValidateFormat([Nic(bridge)], 8);

        if (bridge.Length == 0)
            error.Should().BeNull();
        else
            error.Should().NotBeNull();
    }

    [Theory]
    [InlineData("e1000e,bridge=evil")]
    [InlineData("virtio,queues=8")]
    [InlineData("unknown")]
    public void Models_outside_the_enum_are_rejected(string model)
    {
        NetworkSpecValidator.ValidateFormat([Nic(model: model)], 8).Should().NotBeNull();
    }

    [Fact]
    public void Vlan_range_and_nic_count_are_enforced()
    {
        NetworkSpecValidator.ValidateFormat([Nic(vlan: 5000)], 8).Should().NotBeNull();
        NetworkSpecValidator.ValidateFormat([Nic(vlan: -1)], 8).Should().NotBeNull();
        NetworkSpecValidator.ValidateFormat([Nic(vlan: 4094)], 8).Should().BeNull();
        NetworkSpecValidator
            .ValidateFormat(Enumerable.Range(0, 9).Select(_ => Nic()).ToList(), 8)
            .Should()
            .NotBeNull();
    }

    [Fact]
    public void Non_admins_are_limited_to_the_bridge_allowlist_and_admins_are_not()
    {
        SecuritySettings security = new SecuritySettings { AllowedBridges = ["vmbr1"] };

        NetworkSpecValidator
            .ValidatePolicy([Nic("vmbr9")], security, "vmbr0", false)
            .Should()
            .NotBeNull();
        NetworkSpecValidator
            .ValidatePolicy([Nic("vmbr1")], security, "vmbr0", false)
            .Should()
            .BeNull();
        NetworkSpecValidator
            .ValidatePolicy([Nic("vmbr9")], security, "vmbr0", true)
            .Should()
            .BeNull();
        NetworkSpecValidator
            .ValidatePolicy([Nic("a,b")], security, "vmbr0", true)
            .Should()
            .NotBeNull();
    }

    [Fact]
    public void Empty_allowlist_means_only_the_default_bridge()
    {
        SecuritySettings security = new SecuritySettings();

        NetworkSpecValidator
            .ValidatePolicy([Nic("vmbr0")], security, "vmbr0", false)
            .Should()
            .BeNull();
        NetworkSpecValidator
            .ValidatePolicy([Nic("vmbr5")], security, "vmbr0", false)
            .Should()
            .NotBeNull();
    }
}

public sealed class InputHardeningTests
{
    [Theory]
    [InlineData("good-name", true)]
    [InlineData("good-name\n", false)]
    [InlineData("good name", false)]
    [InlineData("../x", false)]
    public void VmNameValidator_uses_an_absolute_end_anchor(string name, bool valid)
    {
        VmNameValidator.IsValid(name).Should().Be(valid);
    }

    [Fact]
    public void Extracted_folder_must_stay_below_the_extracted_directory()
    {
        string root = Path.Combine(Path.GetTempPath(), "vmm-guard-" + Guid.NewGuid().ToString("N"));
        string inside = Path.Combine(root, "extracted", "img");

        ExtractedFolderGuard.TryResolve(inside, root, out _).Should().BeTrue();
        ExtractedFolderGuard
            .TryResolve(Path.Combine(root, "extracted"), root, out _)
            .Should()
            .BeFalse();
        ExtractedFolderGuard
            .TryResolve(Path.Combine(root, "extracted-evil", "x"), root, out _)
            .Should()
            .BeFalse();
        ExtractedFolderGuard
            .TryResolve(Path.Combine(root, "extracted", "..", "secret"), root, out _)
            .Should()
            .BeFalse();
        ExtractedFolderGuard.TryResolve(@"C:\Windows", root, out _).Should().BeFalse();
        ExtractedFolderGuard.TryResolve("", root, out _).Should().BeFalse();
    }

    [Fact]
    public void Prometheus_labels_are_escaped()
    {
        PrometheusText.Escape("a\"b\\c\nd").Should().Be("a\\\"b\\\\c\\nd");
    }

    [Fact]
    public void Email_values_are_html_encoded()
    {
        PublicUrl.Encode("<script>alert(1)</script>").Should().NotContain("<");
    }

    [Fact]
    public void Public_url_prefers_the_configured_value()
    {
        AppSettings settings = new AppSettings
        {
            Security = new SecuritySettings { PublicBaseUrl = "https://vm.example.com/" },
        };

        PublicUrl.Resolve(settings, "http://evil.example").Should().Be("https://vm.example.com");
        PublicUrl.Resolve(new AppSettings(), "http://host:1/").Should().Be("http://host:1");
    }

    [Fact]
    public void Password_policy_enforces_the_minimum_length()
    {
        SecuritySettings security = new SecuritySettings { MinPasswordLength = 10 };

        PasswordPolicy.Validate("short", security).Should().NotBeNull();
        PasswordPolicy.Validate("long-enough-pw", security).Should().BeNull();
        PasswordPolicy.Validate("   ", security).Should().NotBeNull();
        PasswordPolicy.Validate(new string('x', 300), security).Should().NotBeNull();
    }

    [Fact]
    public void Log_redaction_masks_secrets_and_known_values()
    {
        string text =
            "connect password=Hunter2! token: abc123 Authorization: Bearer xyz.789 and Admin123! done";

        string redacted = LogRedactor.Redact(text, "Admin123!");

        redacted.Should().NotContain("Hunter2").And.NotContain("abc123").And.NotContain("xyz.789");
        redacted.Should().NotContain("Admin123!");
    }

    [Fact]
    public void Origins_are_matched_case_and_slash_insensitively()
    {
        SecuritySettings security = new SecuritySettings
        {
            AllowedOrigins = ["https://Tool.example.com/"],
            PublicBaseUrl = "https://vm.example.com/app",
        };

        OriginPolicy.IsConfiguredOrigin("https://tool.example.com", security).Should().BeTrue();
        OriginPolicy.IsConfiguredOrigin("https://vm.example.com", security).Should().BeTrue();
        OriginPolicy.IsConfiguredOrigin("https://evil.example.com", security).Should().BeFalse();
        OriginPolicy.IsConfiguredOrigin(null, security).Should().BeFalse();
    }

    [Fact]
    public void Webhook_target_policy_blocks_internal_addresses()
    {
        OutboundAddressPolicy.IsBlocked(IPAddress.Parse("127.0.0.1"), false).Should().BeTrue();
        OutboundAddressPolicy.IsBlocked(IPAddress.Parse("10.0.0.1"), false).Should().BeTrue();
        OutboundAddressPolicy
            .IsBlocked(IPAddress.Parse("169.254.169.254"), false)
            .Should()
            .BeTrue();
        OutboundAddressPolicy.IsBlocked(IPAddress.Parse("169.254.169.254"), true).Should().BeTrue();
        OutboundAddressPolicy.IsBlocked(IPAddress.Parse("10.0.0.1"), true).Should().BeFalse();
        OutboundAddressPolicy.IsBlocked(IPAddress.Parse("93.184.216.34"), false).Should().BeFalse();
        OutboundAddressPolicy
            .IsBlocked(IPAddress.Parse("::ffff:10.0.0.1"), false)
            .Should()
            .BeTrue();
    }
}

public sealed class SettingsAccessPolicyTests
{
    [Fact]
    public void Secret_placeholders_are_dropped_when_the_target_changes()
    {
        AppSettings current = new AppSettings
        {
            Proxmox = new ProxmoxSettings { ApiUrl = "https://pve:8006", ApiTokenSecret = "real" },
            SmtpHost = "mail.example.com",
            SmtpPassword = "smtp-real",
        };
        AppSettings incoming = new AppSettings
        {
            Proxmox = new ProxmoxSettings
            {
                ApiUrl = "https://evil:8006",
                ApiTokenSecret = "********",
            },
            SmtpHost = "evil.example.com",
            SmtpPassword = "********",
        };

        SettingsAccessPolicy.RestoreSecrets(current, incoming);

        incoming.Proxmox!.ApiTokenSecret.Should().BeEmpty();
        incoming.SmtpPassword.Should().BeEmpty();
    }

    [Fact]
    public void Secret_placeholders_are_restored_when_the_target_is_unchanged()
    {
        AppSettings current = new AppSettings
        {
            Proxmox = new ProxmoxSettings { ApiUrl = "https://pve:8006/", ApiTokenSecret = "real" },
            DefaultVmPassword = "guest-pw",
        };
        AppSettings incoming = new AppSettings
        {
            Proxmox = new ProxmoxSettings
            {
                ApiUrl = "https://pve:8006",
                ApiTokenSecret = "********",
            },
            DefaultVmPassword = "********",
        };

        SettingsAccessPolicy.RestoreSecrets(current, incoming);

        incoming.Proxmox!.ApiTokenSecret.Should().Be("real");
        incoming.DefaultVmPassword.Should().Be("guest-pw");
    }

    [Fact]
    public void Security_validation_rejects_bad_values()
    {
        SettingsAccessPolicy
            .ValidateSecurity(new SecuritySettings { AllowedGuestSubnets = ["nope"] })
            .Should()
            .NotBeNull();
        SettingsAccessPolicy
            .ValidateSecurity(new SecuritySettings { AllowedOrigins = ["https://x/path"] })
            .Should()
            .NotBeNull();
        SettingsAccessPolicy
            .ValidateSecurity(new SecuritySettings { WinRmAuthentication = "Negotiate" })
            .Should()
            .NotBeNull();
        SettingsAccessPolicy.ValidateSecurity(new SecuritySettings()).Should().BeNull();
    }
}

public sealed class GuestScriptSafetyTests
{
    [Theory]
    [InlineData("a\u2018b", "'a\u2018\u2018b'")]
    [InlineData("a\u2019b", "'a\u2019\u2019b'")]
    [InlineData("a\u201Ab", "'a\u201A\u201Ab'")]
    [InlineData("a\u201Bb", "'a\u201B\u201Bb'")]
    public void Quote_doubles_typographic_single_quotes(string input, string expected)
    {
        GuestScriptBuilder.Quote(input).Should().Be(expected);
    }

    [Fact]
    public void Write_script_never_rescans_substituted_paths_for_placeholders()
    {
        string script = GuestFileService.BuildWriteScript(
            "C:\\@@INPUT@@\\@@OFFSET@@",
            7,
            4,
            true,
            "QUJD"
        );

        script.Should().Contain("'C:\\@@INPUT@@\\@@OFFSET@@'");
        script.Should().Contain("$off = 7");
    }

    [Fact]
    public void System_wrapper_uses_a_private_directory_a_runner_script_and_a_time_limit()
    {
        string wrapper = GuestScriptBuilder.BuildSystemWrapper(90);

        wrapper.Should().Contain("$vmmLimit = 90");
        wrapper.Should().Contain("icacls.exe");
        wrapper.Should().Contain("NewGuid");
        wrapper.Should().Contain("Stop-ScheduledTask");
        wrapper.Should().NotContain("%errorlevel%");
        wrapper.Should().Contain("-OutputFormat Text");
        wrapper.Should().Contain("$ProgressPreference = 'SilentlyContinue'");
    }
}

public sealed class ClixmlCleanerTests
{
    private const string Sample =
        "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">"
        + "<Obj S=\"progress\" RefId=\"0\"><TN RefId=\"0\"><T>System.Management.Automation.PSCustomObject</T></TN>"
        + "<MS><I64 N=\"SourceId\">1</I64><PR N=\"Record\"><AV>Preparing modules</AV></PR></MS></Obj>"
        + "<S S=\"Error\">Rename-Computer : Boom_x000D__x000A_</S>"
        + "<S S=\"Error\">At line:1 char:1_x000D__x000A_</S></Objs>";

    [Fact]
    public void Error_records_become_readable_text_and_progress_is_dropped()
    {
        string cleaned = ClixmlCleaner.Clean(Sample);

        cleaned.Should().Contain("Rename-Computer : Boom").And.Contain("At line:1 char:1");
        cleaned
            .Should()
            .NotContain("CLIXML")
            .And.NotContain("Preparing modules")
            .And.NotContain("_x000D_");
    }

    [Fact]
    public void Plain_text_is_left_alone()
    {
        ClixmlCleaner.Clean("hello\nworld").Should().Be("hello\nworld");
    }

    [Fact]
    public void Exec_output_buffer_never_stores_clixml()
    {
        ExecOutputBuffer buffer = new ExecOutputBuffer();

        buffer.Append(GuestOutputKind.StdErr, Sample);

        buffer.Read(0).Text.Should().NotContain("CLIXML").And.Contain("Boom");
    }

    [Fact]
    public void Error_summary_uses_the_first_stderr_line()
    {
        EnvironmentService
            .ErrorSummary("out\n[stderr]\n" + Sample)
            .Should()
            .Contain("Rename-Computer : Boom");
    }
}

public sealed class GuestLimitsTests
{
    [Fact]
    public void Uploads_beyond_the_limit_are_refused_and_slots_are_released()
    {
        GuestLimits limits = new GuestLimits();

        IDisposable? first = limits.TryBeginUpload("bob", 2);
        IDisposable? second = limits.TryBeginUpload("bob", 2);
        IDisposable? third = limits.TryBeginUpload("bob", 2);

        first.Should().NotBeNull();
        second.Should().NotBeNull();
        third.Should().BeNull();
        limits.TryBeginUpload("alice", 2).Should().NotBeNull();

        first!.Dispose();
        limits.TryBeginUpload("bob", 2).Should().NotBeNull();
    }
}

public sealed class ComputerRenameTests
{
    private sealed class RecordingShell : IGuestShell
    {
        public List<string> Scripts { get; } = [];
        public int RenameExit { get; set; } = 3010;

        public string Name => "recording";
        public int MaxChunkBytes => 1024;

        public Task<bool> IsAvailableAsync(
            GuestTarget target,
            CancellationToken cancellationToken
        ) => Task.FromResult(true);

        public Task<GuestShellResult> RunPowerShellAsync(
            GuestTarget target,
            string script,
            string? stdin,
            Action<GuestOutputKind, string>? onOutput,
            CancellationToken cancellationToken
        )
        {
            Scripts.Add(script);
            int exit = script.Contains("Rename-Computer") ? RenameExit : 0;
            return Task.FromResult(new GuestShellResult(exit, "", ""));
        }
    }

    private static EnvironmentProvisioner Provisioner(RecordingShell shell) =>
        new EnvironmentProvisioner(
            NullLogger<EnvironmentProvisioner>.Instance,
            new GuestShellSelector([shell])
        );

    [Theory]
    [InlineData("steps-dev-1", "STEPS-DEV-1")]
    [InlineData("a-very-long-vm-name-for-a-test", "A-VERY-LONG-")]
    [InlineData("---", "VM")]
    public void Computer_names_are_netbios_safe(string vmName, string prefix)
    {
        string name = EnvironmentProvisioner.ComputerName(vmName);

        name.Length.Should().BeLessThanOrEqualTo(15);
        name.Should().StartWith(prefix.TrimEnd('-')[..Math.Min(prefix.Length, 3)]);
        name.Should().MatchRegex("^[A-Z0-9-]+$");
    }

    [Fact]
    public void Long_names_stay_unique_through_a_hash_suffix()
    {
        EnvironmentProvisioner
            .ComputerName("ci-runner-template-clone-a")
            .Should()
            .NotBe(EnvironmentProvisioner.ComputerName("ci-runner-template-clone-b"));
    }

    private sealed class UnauthorizedThenReadyShell : IGuestShell
    {
        private int _failuresLeft;

        public UnauthorizedThenReadyShell(int failures) => _failuresLeft = failures;

        public int Calls { get; private set; }

        public string Name => "unauthorized-then-ready";

        public int MaxChunkBytes => 1024;

        public Task<bool> IsAvailableAsync(
            GuestTarget target,
            CancellationToken cancellationToken
        ) => Task.FromResult(true);

        public Task<GuestShellResult> RunPowerShellAsync(
            GuestTarget target,
            string script,
            string? stdin,
            Action<GuestOutputKind, string>? onOutput,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            if (_failuresLeft-- > 0)
                throw new InvalidOperationException("WinRM request failed (Unauthorized): ");
            return Task.FromResult(new GuestShellResult(0, "", ""));
        }
    }

    [Fact]
    public async Task WaitForGuest_retries_until_the_guest_accepts_the_login()
    {
        UnauthorizedThenReadyShell shell = new UnauthorizedThenReadyShell(1);
        EnvironmentProvisioner provisioner = new EnvironmentProvisioner(
            NullLogger<EnvironmentProvisioner>.Instance,
            new GuestShellSelector([shell])
        );

        await provisioner.WaitForGuestAsync(
            "vm",
            "10.0.0.5",
            new AppSettings(),
            TimeSpan.FromSeconds(30),
            CancellationToken.None
        );

        shell.Calls.Should().Be(2);
    }

    [Fact]
    public async Task WaitForGuest_gives_up_with_the_login_error_after_the_timeout()
    {
        UnauthorizedThenReadyShell shell = new UnauthorizedThenReadyShell(int.MaxValue);
        EnvironmentProvisioner provisioner = new EnvironmentProvisioner(
            NullLogger<EnvironmentProvisioner>.Instance,
            new GuestShellSelector([shell])
        );

        Func<Task> act = () =>
            provisioner.WaitForGuestAsync(
                "vm",
                "10.0.0.5",
                new AppSettings(),
                TimeSpan.FromMilliseconds(1),
                CancellationToken.None
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*Unauthorized*");
    }

    [Fact]
    public async Task Template_clones_are_renamed_and_rebooted_when_required()
    {
        RecordingShell shell = new RecordingShell();
        EnvironmentProvisioner provisioner = Provisioner(shell);
        EnvironmentProvisioner.RebootGracePeriod = TimeSpan.Zero;
        AppSettings settings = new AppSettings { RenameComputerToVmName = true };

        bool renamed = await provisioner.EnsureComputerNameAsync(
            "steps-dev-1",
            "10.0.0.5",
            settings,
            CancellationToken.None
        );

        renamed.Should().BeTrue();
        shell
            .Scripts.Should()
            .Contain(s => s.Contains("Rename-Computer") && s.Contains("STEPS-DEV-1"));
        shell.Scripts.Should().Contain("Restart-Computer -Force");
    }

    [Fact]
    public async Task Nothing_happens_when_the_name_already_matches_or_the_setting_is_off()
    {
        RecordingShell shell = new RecordingShell { RenameExit = 0 };
        EnvironmentProvisioner provisioner = Provisioner(shell);

        (
            await provisioner.EnsureComputerNameAsync(
                "x",
                "10.0.0.5",
                new AppSettings { RenameComputerToVmName = true },
                CancellationToken.None
            )
        )
            .Should()
            .BeFalse();
        shell.Scripts.Should().NotContain("Restart-Computer -Force");

        RecordingShell off = new RecordingShell();
        (
            await Provisioner(off)
                .EnsureComputerNameAsync(
                    "x",
                    "10.0.0.5",
                    new AppSettings { RenameComputerToVmName = false },
                    CancellationToken.None
                )
        )
            .Should()
            .BeFalse();
        off.Scripts.Should().BeEmpty();
    }

    [Fact]
    public async Task Flush_runs_write_volume_cache_in_the_guest()
    {
        RecordingShell shell = new RecordingShell();
        EnvironmentProvisioner provisioner = Provisioner(shell);

        bool ok = await provisioner.FlushFileSystemAsync(
            "vm1",
            "10.0.0.5",
            new AppSettings(),
            CancellationToken.None
        );

        ok.Should().BeTrue();
        shell.Scripts.Should().ContainSingle().Which.Should().Contain("Write-VolumeCache");
        provisioner.FlushCount("vm1").Should().Be(1);
    }
}

public sealed class LoginThrottleTests
{
    private static LoginThrottle Create(SecuritySettings security, TimeProvider time)
    {
        TestPaths paths = new TestPaths();
        SettingsService settings = new SettingsService(paths);
        settings.Save(new AppSettings { Security = security });
        return new LoginThrottle(settings, time);
    }

    [Fact]
    public void Repeated_failures_lock_and_the_lockout_grows()
    {
        Microsoft.Extensions.Time.Testing.FakeTimeProvider time =
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        LoginThrottle throttle = Create(
            new SecuritySettings { MaxFailedLogins = 3, LoginLockoutMinutes = 1 },
            time
        );

        for (int i = 0; i < 3; i++)
            throttle.RecordFailure("bob", "1.2.3.4");

        throttle.IsBlocked("bob", "1.2.3.4", out TimeSpan first).Should().BeTrue();
        first.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));
        throttle.IsBlocked("alice", "9.9.9.9", out _).Should().BeFalse();

        time.Advance(TimeSpan.FromMinutes(2));
        throttle.IsBlocked("bob", "1.2.3.4", out _).Should().BeFalse();

        for (int i = 0; i < 3; i++)
            throttle.RecordFailure("bob", "1.2.3.4");
        throttle.IsBlocked("bob", "1.2.3.4", out TimeSpan second).Should().BeTrue();
        second.Should().BeGreaterThan(first);
    }

    [Fact]
    public void Success_resets_the_pair_counter()
    {
        LoginThrottle throttle = Create(
            new SecuritySettings { MaxFailedLogins = 3 },
            TimeProvider.System
        );

        throttle.RecordFailure("bob", "1.2.3.4");
        throttle.RecordFailure("bob", "1.2.3.4");
        throttle.RecordSuccess("bob", "1.2.3.4");
        throttle.RecordFailure("bob", "1.2.3.4");

        throttle.IsBlocked("bob", "1.2.3.4", out _).Should().BeFalse();
    }

    [Fact]
    public void Disabled_limit_never_blocks()
    {
        LoginThrottle throttle = Create(
            new SecuritySettings { MaxFailedLogins = 0 },
            TimeProvider.System
        );

        for (int i = 0; i < 50; i++)
            throttle.RecordFailure("bob", "1.2.3.4");

        throttle.IsBlocked("bob", "1.2.3.4", out _).Should().BeFalse();
    }

    [Fact]
    public void Failures_from_many_sources_never_block_the_user_from_a_clean_source()
    {
        LoginThrottle throttle = Create(
            new SecuritySettings { MaxFailedLogins = 3 },
            TimeProvider.System
        );

        for (int i = 0; i < 60; i++)
            throttle.RecordFailure("bob", "50.0.0." + i);

        throttle.IsBlocked("bob", "60.0.0.1", out _).Should().BeFalse();
        throttle.GetFailureDelay("bob").Should().BeGreaterThan(TimeSpan.Zero);
        throttle.GetFailureDelay("alice").Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Success_clears_the_soft_user_delay()
    {
        LoginThrottle throttle = Create(
            new SecuritySettings { MaxFailedLogins = 3 },
            TimeProvider.System
        );
        for (int i = 0; i < 60; i++)
            throttle.RecordFailure("bob", "50.0.0." + i);

        throttle.RecordSuccess("bob", "60.0.0.1");

        throttle.GetFailureDelay("bob").Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Soft_delay_ends_with_the_lockout()
    {
        Microsoft.Extensions.Time.Testing.FakeTimeProvider time =
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        LoginThrottle throttle = Create(
            new SecuritySettings { MaxFailedLogins = 1, LoginLockoutMinutes = 1 },
            time
        );
        for (int i = 0; i < 10; i++)
            throttle.RecordFailure("bob", "50.0.0." + i);
        throttle.GetFailureDelay("bob").Should().BeGreaterThan(TimeSpan.Zero);

        time.Advance(TimeSpan.FromHours(2));

        throttle.GetFailureDelay("bob").Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Ipv6_addresses_are_aggregated_per_slash_64()
    {
        LoginThrottle throttle = Create(
            new SecuritySettings { MaxFailedLogins = 2 },
            TimeProvider.System
        );

        for (int i = 0; i < 8; i++)
            throttle.RecordFailure("user" + i, "2001:db8:1:2::" + (i + 1).ToString("x"));

        throttle.IsBlocked("victim", "2001:db8:1:2:aaaa::9", out _).Should().BeTrue();
        throttle.IsBlocked("victim", "2001:db8:1:3::1", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("::ffff:1.2.3.4", "1.2.3.4")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData(null, "unknown")]
    public void Addresses_are_normalized(string? input, string expected)
    {
        LoginThrottle.NormalizeAddress(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData(null)]
    public void Indistinguishable_sources_do_not_share_a_hard_address_lock(string? address)
    {
        LoginThrottle throttle = Create(
            new SecuritySettings { MaxFailedLogins = 2 },
            TimeProvider.System
        );

        for (int i = 0; i < 100; i++)
            throttle.RecordFailure("user" + i, address);

        throttle.IsBlocked("victim", address, out _).Should().BeFalse();
        throttle.RecordFailure("victim", address);
        throttle.RecordFailure("victim", address);
        throttle.IsBlocked("victim", address, out _).Should().BeTrue();
    }
}
