namespace VmManager.Agent.Services.Rdp.WebTunnel;

public sealed class GuacOptions
{
    public const string SectionName = "VmManager:Guacd";

    public GuacdMode Mode { get; set; } = GuacdMode.Disabled;

    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 4822;

    public int IdleTimeoutMinutes { get; set; }

    public int MaxSessionsPerVm { get; set; }

    public int MaxSessionsPerUser { get; set; }

    public int ShareTtlMinutes { get; set; } = 60;

    public int MaxSharesPerSession { get; set; } = 5;

    public int AuthorizationRecheckSeconds { get; set; } = 30;

    public string DrivePathRoot { get; set; } = "/tmp";

    public string RecordingPathRoot { get; set; } = "/tmp/vmm-recordings";

    public string Security { get; set; } = "any";

    public bool IgnoreCertificate { get; set; } = true;

    public string ServerLayout { get; set; } = "de-de-qwertz";

    public string Timezone { get; set; } = "Europe/Berlin";

    public bool DisableGfx { get; set; }

    public bool ReadOnly { get; set; }

    public bool AllowClipboard { get; set; } = true;

    public bool EnableAudio { get; set; } = true;

    public bool EnableDrive { get; set; } = true;

    public bool Recording { get; set; }

    public GuacdContainerOptions Container { get; set; } = new GuacdContainerOptions();

    public Dictionary<string, string> HostOverrides { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, GuacProfileOptions> Profiles { get; set; } =
        new Dictionary<string, GuacProfileOptions>(StringComparer.OrdinalIgnoreCase);
}
