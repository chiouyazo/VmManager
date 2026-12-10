namespace VmManager.Backends.Shared;

/// <summary>Keeps image imports inside the managed <c>extracted</c> directory.</summary>
public static class ExtractedFolderGuard
{
    public static bool TryResolve(string? folder, string localVmPath, out string resolved)
    {
        resolved = "";
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(localVmPath))
            return false;
        if (folder.Contains('\0') || localVmPath.Contains('\0'))
            return false;

        string root = Path.GetFullPath(Path.Combine(Path.GetFullPath(localVmPath), "extracted"));
        string candidate = Path.GetFullPath(folder);
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootWithSeparator, comparison) || candidate.Length == root.Length)
            return false;

        resolved = candidate.TrimEnd(Path.DirectorySeparatorChar);
        return true;
    }

    public static string Require(string? folder, string localVmPath)
    {
        if (!TryResolve(folder, localVmPath, out string resolved))
            throw new ArgumentException(
                "The image folder must be located inside the managed 'extracted' directory.",
                nameof(folder)
            );
        return resolved;
    }
}
