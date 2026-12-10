using System.Text;

namespace VmManager.Agent.Features.Guest;

public static class GuestScriptBuilder
{
    private static readonly char[] SingleQuoteLookalikes = ['\'', '‘', '’', '‚', '‛'];

    public static string Quote(string value)
    {
        StringBuilder sb = new StringBuilder("'");
        foreach (char c in value ?? "")
        {
            sb.Append(c);
            if (Array.IndexOf(SingleQuoteLookalikes, c) >= 0)
                sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    /// <summary>Builds the PowerShell script that runs a <see cref="GuestExecRequest"/> inside the guest.</summary>
    public static string BuildExecScript(GuestExecRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool hasScript = !string.IsNullOrWhiteSpace(request.Script);
        bool hasCommand = !string.IsNullOrWhiteSpace(request.Command);
        if (hasScript == hasCommand)
            throw new ArgumentException("Provide exactly one of script or command.");

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("$ProgressPreference = 'SilentlyContinue'");

        foreach ((string key, string value) in request.Environment)
        {
            if (!IsValidEnvironmentName(key))
                throw new ArgumentException($"Invalid environment variable name '{key}'.");
            sb.AppendLine(
                $"[Environment]::SetEnvironmentVariable({Quote(key)}, {Quote(value)}, 'Process')"
            );
        }

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
            sb.AppendLine($"Set-Location -LiteralPath {Quote(request.WorkingDirectory)}");

        bool cmdShell = string.Equals(request.Shell, "cmd", StringComparison.OrdinalIgnoreCase);
        if (hasCommand)
        {
            sb.Append("& ").Append(Quote(request.Command!));
            foreach (string argument in request.Arguments)
                sb.Append(' ').Append(Quote(argument));
            sb.AppendLine();
            sb.AppendLine("if ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }");
        }
        else if (cmdShell)
        {
            sb.AppendLine(
                "$vmmCmd = Join-Path ([IO.Path]::GetTempPath()) ('vmm-' + [guid]::NewGuid().ToString('N') + '.cmd')"
            );
            sb.AppendLine(
                $"[IO.File]::WriteAllText($vmmCmd, {Quote(request.Script!)}, [Text.Encoding]::ASCII)"
            );
            sb.AppendLine("& cmd.exe /c $vmmCmd");
            sb.AppendLine("$vmmExit = $LASTEXITCODE");
            sb.AppendLine("Remove-Item -LiteralPath $vmmCmd -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("exit $vmmExit");
        }
        else
        {
            sb.AppendLine(request.Script);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Wraps a script so it runs as NT AUTHORITY\SYSTEM through a one-shot scheduled task. The
    /// script text is read from stdin (base64) and the task output is streamed back. The task is
    /// stopped when the time limit passes or the wrapper ends.
    /// </summary>
    public static string BuildSystemWrapper(int timeoutSeconds) =>
        SystemWrapperTemplate.Replace(
            "@@LIMIT@@",
            Math.Max(0, timeoutSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal
        );

    public static string SystemWrapperScript => BuildSystemWrapper(0);

    private const string SystemWrapperTemplate = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $vmmLimit = @@LIMIT@@
        $vmmId = [guid]::NewGuid().ToString('N')
        $vmmRoot = Join-Path $env:ProgramData 'VmManagerExec'
        New-Item -ItemType Directory -Force -Path $vmmRoot | Out-Null
        $vmmDir = Join-Path $vmmRoot $vmmId
        New-Item -ItemType Directory -Force -Path $vmmDir | Out-Null
        foreach ($vmmPath in @($vmmRoot, $vmmDir)) {
            & icacls.exe $vmmPath /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
        }
        $vmmPs1 = Join-Path $vmmDir 'script.ps1'
        $vmmRunner = Join-Path $vmmDir 'runner.ps1'
        $vmmLog = Join-Path $vmmDir 'out.log'
        $vmmRc = Join-Path $vmmDir 'exit.rc'
        $vmmB64 = [Console]::In.ReadToEnd().Trim()
        [IO.File]::WriteAllBytes($vmmPs1, [Convert]::FromBase64String($vmmB64))
        $vmmRunnerText = @"
        `$ProgressPreference = 'SilentlyContinue'
        `$vmmCode = 0
        try {
            & '$vmmPs1' *>&1 | Out-File -FilePath '$vmmLog' -Encoding utf8 -Append
            if (`$null -ne `$LASTEXITCODE) { `$vmmCode = `$LASTEXITCODE } elseif (-not `$?) { `$vmmCode = 1 }
        } catch {
            (`$_ | Out-String) | Out-File -FilePath '$vmmLog' -Encoding utf8 -Append
            `$vmmCode = 1
        }
        [IO.File]::WriteAllText('$vmmRc', [string]`$vmmCode)
        "@
        [IO.File]::WriteAllText($vmmRunner, $vmmRunnerText)
        $vmmTask = "vmm-$vmmId"
        $vmmArg = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -File `"$vmmRunner`""
        $vmmAction = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $vmmArg
        $vmmPrincipal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
        $vmmSettings = New-ScheduledTaskSettingsSet
        if ($vmmLimit -gt 0) { $vmmSettings.ExecutionTimeLimit = 'PT' + $vmmLimit + 'S' }
        Register-ScheduledTask -TaskName $vmmTask -Action $vmmAction -Principal $vmmPrincipal -Settings $vmmSettings -Force | Out-Null
        Start-ScheduledTask -TaskName $vmmTask
        $vmmPos = 0
        $vmmExit = 1
        $vmmStart = Get-Date
        try {
            while ($true) {
                if (Test-Path -LiteralPath $vmmLog) {
                    $fs = [IO.File]::Open($vmmLog, 'Open', 'Read', 'ReadWrite')
                    try {
                        if ($fs.Length -gt $vmmPos) {
                            [void]$fs.Seek($vmmPos, 'Begin')
                            $buf = New-Object byte[] ($fs.Length - $vmmPos)
                            $n = $fs.Read($buf, 0, $buf.Length)
                            [Console]::Out.Write([Text.Encoding]::UTF8.GetString($buf, 0, $n))
                            [Console]::Out.Flush()
                            $vmmPos += $n
                        }
                    } finally { $fs.Dispose() }
                }
                if (Test-Path -LiteralPath $vmmRc) {
                    Start-Sleep -Milliseconds 300
                    $vmmExit = [int]((Get-Content -LiteralPath $vmmRc -Raw).Trim())
                    break
                }
                if ($vmmLimit -gt 0 -and ((Get-Date) - $vmmStart).TotalSeconds -gt ($vmmLimit + 30)) {
                    $vmmExit = 124
                    break
                }
                Start-Sleep -Milliseconds 500
            }
            if (Test-Path -LiteralPath $vmmLog) {
                $all = [IO.File]::ReadAllBytes($vmmLog)
                if ($all.Length -gt $vmmPos) {
                    [Console]::Out.Write([Text.Encoding]::UTF8.GetString($all, $vmmPos, $all.Length - $vmmPos))
                }
            }
        } finally {
            Stop-ScheduledTask -TaskName $vmmTask -ErrorAction SilentlyContinue
            Unregister-ScheduledTask -TaskName $vmmTask -Confirm:$false -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $vmmDir -Recurse -Force -ErrorAction SilentlyContinue
        }
        exit $vmmExit
        """;

    private static bool IsValidEnvironmentName(string name) =>
        !string.IsNullOrEmpty(name)
        && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '(' or ')')
        && !char.IsDigit(name[0]);
}
