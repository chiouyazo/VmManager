namespace VmManager.Agent.Services.Rdp.WebTunnel.Models;

public sealed class VmTarget
{
    public string Host { get; set; } = "";

    public int Port { get; set; } = 3389;

    public string Username { get; set; } = "";

    public string Password { get; set; } = "";

    public string Domain { get; set; } = "";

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
}
