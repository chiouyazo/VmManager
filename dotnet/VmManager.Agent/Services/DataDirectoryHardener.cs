using System.Security.AccessControl;
using System.Security.Principal;
using Serilog;

namespace VmManager.Agent.Services;

/// <summary>Restricts the data directory to the service account and administrators. New files inherit the restriction.</summary>
public static class DataDirectoryHardener
{
    public static void Harden(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        try
        {
            Directory.CreateDirectory(directory);
            if (OperatingSystem.IsWindows())
                HardenWindows(directory);
            else
                HardenUnix(directory);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not restrict permissions on {Directory}", directory);
        }
    }

    public static void HardenFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            if (OperatingSystem.IsWindows())
                HardenWindowsFile(path);
            else
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not restrict permissions on {Path}", path);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void HardenWindowsFile(string path)
    {
        FileSecurity security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (
            SecurityIdentifier sid in new SecurityIdentifier[]
            {
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                WindowsIdentity.GetCurrent().User!,
            }
        )
        {
            security.AddAccessRule(
                new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow)
            );
        }
        new FileInfo(path).SetAccessControl(security);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void HardenWindows(string directory)
    {
        DirectoryInfo info = new DirectoryInfo(directory);
        DirectorySecurity security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);

        const InheritanceFlags inherit =
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (
            SecurityIdentifier sid in new SecurityIdentifier[]
            {
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                WindowsIdentity.GetCurrent().User!,
            }
        )
        {
            security.AddAccessRule(
                new FileSystemAccessRule(
                    sid,
                    FileSystemRights.FullControl,
                    inherit,
                    PropagationFlags.None,
                    AccessControlType.Allow
                )
            );
        }
        info.SetAccessControl(security);
    }

    private static void HardenUnix(string directory)
    {
        File.SetUnixFileMode(
            directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );
        foreach (
            string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        )
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
