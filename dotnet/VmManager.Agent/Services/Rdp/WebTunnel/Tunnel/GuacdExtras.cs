using System.Security.Cryptography;
using System.Text;
using VmManager.Agent.Services.Rdp.WebTunnel.Models;

namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

public static class GuacdExtras
{
    public static void Apply(
        Dictionary<string, string> parameters,
        VmTarget target,
        string vmName,
        DateTimeOffset now,
        GuacOptions options
    )
    {
        string uniqueName = UniqueSegment(vmName);

        if (target.EnableDrive)
        {
            parameters["enable-drive"] = "true";
            parameters["drive-name"] = "Browser";
            parameters["drive-path"] =
                options.DrivePathRoot.TrimEnd('/') + "/vmm-drive-" + uniqueName;
            parameters["create-drive-path"] = "true";
            parameters["disable-download"] = target.ReadOnly ? "true" : "false";
            parameters["disable-upload"] = target.ReadOnly ? "true" : "false";
        }

        if (target.Recording)
        {
            parameters["recording-path"] = options.RecordingPathRoot;
            parameters["recording-name"] =
                uniqueName
                + "-"
                + now.ToString("yyyyMMdd-HHmmssfff")
                + "-"
                + Guid.NewGuid().ToString("N")[..6];
            parameters["create-recording-path"] = "true";
        }
    }

    public static string SafeSegment(string value)
    {
        char[] chars = value
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')
            .ToArray();
        return new string(chars);
    }

    public static string UniqueSegment(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
        return SafeSegment(value) + "-" + Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }
}
