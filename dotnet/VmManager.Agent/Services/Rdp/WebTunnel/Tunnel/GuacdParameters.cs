using VmManager.Agent.Services.Rdp.WebTunnel.Models;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Routing;

namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

public static class GuacdParameters
{
    public static Dictionary<string, string> ForRdp(VmTarget target, LaunchProfile? profile)
    {
        Dictionary<string, string> parameters = new Dictionary<string, string>
        {
            ["hostname"] = target.Host,
            ["port"] = target.Port.ToString(),
            ["username"] = target.Username,
            ["password"] = target.Password,
            ["domain"] = target.Domain,
            ["security"] = target.Security,
            ["ignore-cert"] = target.IgnoreCertificate ? "true" : "false",
            ["server-layout"] = target.ServerLayout,
            ["timezone"] = target.Timezone,
            ["resize-method"] = "display-update",
            ["read-only"] = target.ReadOnly ? "true" : "false",
            ["disable-copy"] = target.AllowClipboard ? "false" : "true",
            ["disable-paste"] = target.AllowClipboard ? "false" : "true",
            ["disable-gfx"] = target.DisableGfx ? "true" : "false",
            ["disable-audio"] = target.EnableAudio ? "false" : "true",
            ["enable-wallpaper"] = "false",
            ["enable-font-smoothing"] = "true",
        };

        if (profile == null || string.IsNullOrWhiteSpace(profile.Program))
            return parameters;

        if (profile.Mode == LaunchMode.RemoteApp)
        {
            parameters["remote-app"] = profile.Program;
            if (!string.IsNullOrWhiteSpace(profile.WorkingDirectory))
                parameters["remote-app-dir"] = profile.WorkingDirectory;
            if (!string.IsNullOrWhiteSpace(profile.Arguments))
                parameters["remote-app-args"] = profile.Arguments;
        }
        else
        {
            parameters["initial-program"] = profile.Program;
        }

        return parameters;
    }
}
