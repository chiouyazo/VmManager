using System.Globalization;

namespace VmManager.Agent.Features.Guest;

public sealed class GuestFileException : Exception
{
    public GuestFileException(string message)
        : base(message) { }
}

public sealed class GuestFileOffsetException : Exception
{
    public GuestFileOffsetException(string message)
        : base(message) { }
}

/// <summary>File access inside a guest, implemented with PowerShell scripts over any <see cref="IGuestShell"/>.</summary>
public static class GuestFileService
{
    public const int DefaultChunkBytes = 192 * 1024;
    private const int EmbeddedChunkBytes = 1800;

    private const string ReadTemplate = """
        $ErrorActionPreference = 'Stop'
        $p = @@PATH@@
        $fs = [IO.File]::Open($p, 'Open', 'Read', 'ReadWrite')
        try {
            [void]$fs.Seek(@@OFFSET@@, 'Begin')
            $buf = New-Object byte[] @@LENGTH@@
            $n = $fs.Read($buf, 0, $buf.Length)
            [Console]::Out.Write([Convert]::ToBase64String($buf, 0, $n))
        } finally { $fs.Dispose() }
        """;

    private const string StatTemplate = """
        $ErrorActionPreference = 'Stop'
        $p = @@PATH@@
        if (Test-Path -LiteralPath $p) {
            $i = Get-Item -LiteralPath $p -Force
            $size = 0
            if (-not $i.PSIsContainer) { $size = $i.Length }
            [Console]::Out.Write(('{0}|{1}|{2}' -f [int]$i.PSIsContainer, $size, $i.LastWriteTimeUtc.ToString('o')))
        } else { [Console]::Out.Write('MISSING') }
        """;

    private const string ListTemplate = """
        $ErrorActionPreference = 'Stop'
        $p = @@PATH@@
        if (-not (Test-Path -LiteralPath $p -PathType Container)) { [Console]::Out.Write('MISSING'); exit 0 }
        foreach ($i in Get-ChildItem -LiteralPath $p -Force) {
            $size = 0
            if (-not $i.PSIsContainer) { $size = $i.Length }
            [Console]::Out.WriteLine(('{0}|{1}|{2}|{3}' -f [int]$i.PSIsContainer, $size, $i.LastWriteTimeUtc.ToString('o'), $i.FullName))
        }
        """;

    private const string DeleteTemplate = """
        $ErrorActionPreference = 'Stop'
        $p = @@PATH@@
        if (-not (Test-Path -LiteralPath $p)) { [Console]::Out.Write('MISSING'); exit 0 }
        Remove-Item -LiteralPath $p -Force -Recurse
        [Console]::Out.Write('OK')
        """;

    private const string WriteTemplate = """
        $ErrorActionPreference = 'Stop'
        $p = @@PATH@@
        $off = @@OFFSET@@
        @@INPUT@@
        $bytes = [Convert]::FromBase64String($b64.Trim())
        if ($bytes.Length -ne @@EXPECTED@@) { throw 'STDIN_MISMATCH' }
        $dir = [IO.Path]::GetDirectoryName($p)
        if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
        if ($off -eq 0) { $mode = [IO.FileMode]::Create } else {
            if (-not (Test-Path -LiteralPath $p) -or (Get-Item -LiteralPath $p).Length -ne $off) { throw 'OFFSET_MISMATCH' }
            $mode = [IO.FileMode]::Open
        }
        $fs = [IO.File]::Open($p, $mode, [IO.FileAccess]::Write, [IO.FileShare]::Read)
        try {
            if ($off -gt 0) { [void]$fs.Seek($off, 'Begin') }
            $fs.Write($bytes, 0, $bytes.Length)
        } finally { $fs.Dispose() }
        [Console]::Out.Write($off + $bytes.Length)
        """;

    public static async Task<long> WriteChunkAsync(
        IGuestShell shell,
        GuestTarget target,
        string path,
        long offset,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(target);
        ValidatePath(path);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        string b64 = Convert.ToBase64String(data.Span);
        GuestShellResult result = await shell.RunPowerShellAsync(
            target,
            BuildWriteScript(path, offset, data.Length, false, ""),
            b64,
            null,
            cancellationToken
        );

        if (
            result.ExitCode != 0
            && result.StdErr.Contains("STDIN_MISMATCH", StringComparison.Ordinal)
        )
            return await WriteEmbeddedAsync(shell, target, path, offset, data, cancellationToken);

        return ParseWriteResult(result, path);
    }

    public static async Task<byte[]> ReadChunkAsync(
        IGuestShell shell,
        GuestTarget target,
        string path,
        long offset,
        int length,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(target);
        ValidatePath(path);

        string script = ReadTemplate
            .Replace(
                "@@OFFSET@@",
                offset.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal
            )
            .Replace(
                "@@LENGTH@@",
                length.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal
            )
            .Replace("@@PATH@@", GuestScriptBuilder.Quote(path), StringComparison.Ordinal);
        GuestShellResult result = await shell.RunPowerShellAsync(
            target,
            script,
            null,
            null,
            cancellationToken
        );
        if (result.ExitCode != 0)
            throw new GuestFileException(FirstLine(result.StdErr, "Reading the file failed."));

        string text = result.StdOut.Trim();
        return text.Length == 0 ? [] : Convert.FromBase64String(text);
    }

    public static async Task<GuestFileInfo> StatAsync(
        IGuestShell shell,
        GuestTarget target,
        string path,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(target);
        ValidatePath(path);

        GuestShellResult result = await shell.RunPowerShellAsync(
            target,
            StatTemplate.Replace(
                "@@PATH@@",
                GuestScriptBuilder.Quote(path),
                StringComparison.Ordinal
            ),
            null,
            null,
            cancellationToken
        );
        if (result.ExitCode != 0)
            throw new GuestFileException(FirstLine(result.StdErr, "Stat failed."));

        return ParseStat(path, result.StdOut.Trim());
    }

    public static async Task<List<GuestFileInfo>> ListAsync(
        IGuestShell shell,
        GuestTarget target,
        string path,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(target);
        ValidatePath(path);

        GuestShellResult result = await shell.RunPowerShellAsync(
            target,
            ListTemplate.Replace(
                "@@PATH@@",
                GuestScriptBuilder.Quote(path),
                StringComparison.Ordinal
            ),
            null,
            null,
            cancellationToken
        );
        if (result.ExitCode != 0)
            throw new GuestFileException(FirstLine(result.StdErr, "Listing failed."));
        if (result.StdOut.Trim() == "MISSING")
            throw new FileNotFoundException(path);

        List<GuestFileInfo> entries = [];
        foreach (string line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.TrimEnd('\r').Split('|', 4);
            if (parts.Length < 4)
                continue;
            entries.Add(
                new GuestFileInfo
                {
                    Path = parts[3],
                    Exists = true,
                    IsDirectory = parts[0] == "1",
                    Size = long.Parse(parts[1], CultureInfo.InvariantCulture),
                    LastWriteUtc = ParseDate(parts[2]),
                }
            );
        }
        return entries;
    }

    public static async Task DeleteAsync(
        IGuestShell shell,
        GuestTarget target,
        string path,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(target);
        ValidatePath(path);

        GuestShellResult result = await shell.RunPowerShellAsync(
            target,
            DeleteTemplate.Replace(
                "@@PATH@@",
                GuestScriptBuilder.Quote(path),
                StringComparison.Ordinal
            ),
            null,
            null,
            cancellationToken
        );
        if (result.ExitCode != 0)
            throw new GuestFileException(FirstLine(result.StdErr, "Delete failed."));
        if (result.StdOut.Trim() == "MISSING")
            throw new FileNotFoundException(path);
    }

    internal static string BuildWriteScript(
        string path,
        long offset,
        int expectedLength,
        bool embedded,
        string embeddedBase64
    )
    {
        string input = embedded
            ? "$b64 = " + GuestScriptBuilder.Quote(embeddedBase64)
            : "$b64 = [Console]::In.ReadToEnd()";
        return WriteTemplate
            .Replace("@@INPUT@@", input, StringComparison.Ordinal)
            .Replace(
                "@@OFFSET@@",
                offset.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal
            )
            .Replace(
                "@@EXPECTED@@",
                expectedLength.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal
            )
            .Replace("@@PATH@@", GuestScriptBuilder.Quote(path), StringComparison.Ordinal);
    }

    private static async Task<long> WriteEmbeddedAsync(
        IGuestShell shell,
        GuestTarget target,
        string path,
        long offset,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken
    )
    {
        long position = offset;
        int sent = 0;
        do
        {
            int count = Math.Min(EmbeddedChunkBytes, data.Length - sent);
            string b64 = Convert.ToBase64String(data.Span.Slice(sent, count));
            GuestShellResult result = await shell.RunPowerShellAsync(
                target,
                BuildWriteScript(path, position, count, true, b64),
                null,
                null,
                cancellationToken
            );
            position = ParseWriteResult(result, path);
            sent += count;
        } while (sent < data.Length);
        return position;
    }

    private static long ParseWriteResult(GuestShellResult result, string path)
    {
        if (result.ExitCode != 0)
        {
            if (result.StdErr.Contains("OFFSET_MISMATCH", StringComparison.Ordinal))
                throw new GuestFileOffsetException(
                    $"The guest file '{path}' does not have the expected length for this offset."
                );
            throw new GuestFileException(FirstLine(result.StdErr, "Writing the file failed."));
        }

        return long.Parse(result.StdOut.Trim(), CultureInfo.InvariantCulture);
    }

    private static GuestFileInfo ParseStat(string path, string text)
    {
        if (text == "MISSING" || text.Length == 0)
            return new GuestFileInfo { Path = path, Exists = false };

        string[] parts = text.Split('|');
        if (parts.Length < 3)
            throw new GuestFileException($"Unexpected stat output: {text}");

        return new GuestFileInfo
        {
            Path = path,
            Exists = true,
            IsDirectory = parts[0] == "1",
            Size = long.Parse(parts[1], CultureInfo.InvariantCulture),
            LastWriteUtc = ParseDate(parts[2]),
        };
    }

    private static DateTime? ParseDate(string text) =>
        DateTime.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out DateTime parsed
        )
            ? parsed
            : null;

    private static string FirstLine(string stderr, string fallback)
    {
        string? line = stderr
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(line) ? fallback : line;
    }

    private static void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A guest path is required.", nameof(path));
        if (path.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("Invalid guest path.", nameof(path));
    }
}
