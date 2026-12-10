using System.Collections.Concurrent;
using System.Text;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Guest;

/// <summary>Append-only output of an exec job, readable by character offset.</summary>
public sealed class ExecOutputBuffer
{
    public const int MaxChars = 8 * 1024 * 1024;

    private readonly StringBuilder _all = new StringBuilder();
    private readonly StringBuilder _out = new StringBuilder();
    private readonly StringBuilder _err = new StringBuilder();
    private readonly object _lock = new object();

    public bool Truncated { get; private set; }

    public long Length
    {
        get
        {
            lock (_lock)
            {
                return _all.Length;
            }
        }
    }

    public void Append(GuestOutputKind kind, string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        if (ClixmlCleaner.ContainsClixml(text))
        {
            text = ClixmlCleaner.Clean(text);
            if (text.Length == 0)
                return;
        }

        lock (_lock)
        {
            if (_all.Length + text.Length > MaxChars)
            {
                Truncated = true;
                int allowed = Math.Max(0, MaxChars - _all.Length);
                text = text[..allowed];
                if (text.Length == 0)
                    return;
            }

            _all.Append(text);
            (kind == GuestOutputKind.StdErr ? _err : _out).Append(text);
        }
    }

    public (string Text, long NextOffset) Read(long offset, string stream = "all")
    {
        lock (_lock)
        {
            StringBuilder source = stream.ToLowerInvariant() switch
            {
                "stdout" => _out,
                "stderr" => _err,
                _ => _all,
            };
            long start = Math.Clamp(offset, 0, source.Length);
            return (source.ToString((int)start, (int)(source.Length - start)), source.Length);
        }
    }
}

public sealed class GuestExecJob
{
    private readonly object _lock = new object();
    private readonly CancellationTokenSource _cts;
    private readonly TaskCompletionSource _done = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public GuestExecJob(
        string id,
        string vmName,
        string owner,
        string transport,
        CancellationTokenSource cts
    )
    {
        Id = id;
        VmName = vmName;
        Owner = owner;
        Transport = transport;
        _cts = cts;
        StartedAt = DateTime.UtcNow;
    }

    public string Id { get; }
    public string VmName { get; }
    public string Owner { get; }
    public string Transport { get; }
    public DateTime StartedAt { get; }
    public DateTime? FinishedAt { get; private set; }
    public GuestExecStatus Status { get; private set; } = GuestExecStatus.Running;
    public int? ExitCode { get; private set; }
    public string? Error { get; private set; }
    public ExecOutputBuffer Output { get; } = new ExecOutputBuffer();
    public Task Completion => _done.Task;
    public bool IsFinished => Status != GuestExecStatus.Running;

    public bool CancelRequested { get; private set; }

    public void Cancel()
    {
        CancelRequested = true;
        _cts.Cancel();
    }

    internal void Finish(GuestExecStatus status, int? exitCode, string? error)
    {
        lock (_lock)
        {
            if (IsFinished)
                return;
            Status = status;
            ExitCode = exitCode;
            Error = error;
            FinishedAt = DateTime.UtcNow;
        }
        _done.TrySetResult();
    }
}

public sealed class GuestExecManager
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(2);
    private const int MaxTimeoutSeconds = 4 * 3600;
    private const int MaxFinishedJobs = 200;

    private readonly ConcurrentDictionary<string, GuestExecJob> _jobs =
        new ConcurrentDictionary<string, GuestExecJob>();
    private readonly GuestCredentialResolver _credentials;
    private readonly GuestShellSelector _selector;
    private readonly ILogger<GuestExecManager> _logger;
    private readonly SettingsService _settings;

    public GuestExecManager(
        GuestCredentialResolver credentials,
        GuestShellSelector selector,
        SettingsService settings,
        ILogger<GuestExecManager> logger
    )
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _credentials = credentials;
        _selector = selector;
        _settings = settings;
        _logger = logger;
    }

    public async Task<GuestExecJob> StartAsync(
        string vmName,
        GuestExecRequest request,
        string owner,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        PurgeOld();

        int limit = _settings.Load().EffectiveSecurity.MaxExecJobsPerUser;
        if (
            limit > 0
            && _jobs.Values.Count(j =>
                !j.IsFinished && string.Equals(j.Owner, owner, StringComparison.OrdinalIgnoreCase)
            ) >= limit
        )
            throw new GuestLimitException(
                $"At most {limit} exec jobs may run in parallel per user."
            );

        string script = GuestScriptBuilder.BuildExecScript(request);
        GuestTarget target = await _credentials.ResolveAsync(
            vmName,
            owner,
            request.RunAs,
            cancellationToken
        );
        IGuestShell shell = await _selector.SelectAsync(
            target,
            request.Transport,
            cancellationToken
        );

        int timeoutSeconds = Math.Clamp(
            request.TimeoutSeconds <= 0 ? 600 : request.TimeoutSeconds,
            1,
            MaxTimeoutSeconds
        );
        string? stdin = null;
        if (request.RunAs?.System == true)
        {
            stdin = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
            script = GuestScriptBuilder.BuildSystemWrapper(timeoutSeconds);
        }

        CancellationTokenSource cts = new CancellationTokenSource(
            TimeSpan.FromSeconds(timeoutSeconds)
        );
        GuestExecJob job = new GuestExecJob(
            Guid.NewGuid().ToString("N")[..12],
            vmName,
            owner,
            shell.Name,
            cts
        );
        _jobs[job.Id] = job;

        _ = RunAsync(job, shell, target, script, stdin, cts);
        return job;
    }

    public GuestExecJob? Get(string id) => _jobs.GetValueOrDefault(id);

    public List<GuestExecJob> ListForVm(string vmName) =>
        _jobs
            .Values.Where(j => string.Equals(j.VmName, vmName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(j => j.StartedAt)
            .ToList();

    public static GuestExecInfo ToInfo(GuestExecJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new GuestExecInfo
        {
            Id = job.Id,
            VmName = job.VmName,
            Status = job.Status,
            ExitCode = job.ExitCode,
            Transport = job.Transport,
            Owner = job.Owner,
            StartedAt = job.StartedAt,
            FinishedAt = job.FinishedAt,
            OutputLength = job.Output.Length,
            Error = job.Error,
        };
    }

    public static GuestExecOutput ReadOutput(GuestExecJob job, long offset, string stream = "all")
    {
        ArgumentNullException.ThrowIfNull(job);
        (string text, long next) = job.Output.Read(offset, stream);
        return new GuestExecOutput
        {
            Id = job.Id,
            Status = job.Status,
            ExitCode = job.ExitCode,
            Offset = offset,
            NextOffset = next,
            Text = text,
            Complete = job.IsFinished,
            Truncated = job.Output.Truncated,
        };
    }

    private async Task RunAsync(
        GuestExecJob job,
        IGuestShell shell,
        GuestTarget target,
        string script,
        string? stdin,
        CancellationTokenSource cts
    )
    {
        try
        {
            GuestShellResult result = await shell.RunPowerShellAsync(
                target,
                script,
                stdin,
                job.Output.Append,
                cts.Token
            );
            job.Finish(
                result.ExitCode == 0 ? GuestExecStatus.Completed : GuestExecStatus.Failed,
                result.ExitCode,
                null
            );
        }
        catch (OperationCanceledException)
        {
            bool timedOut = !job.CancelRequested;
            job.Finish(
                timedOut ? GuestExecStatus.TimedOut : GuestExecStatus.Cancelled,
                null,
                timedOut ? "Execution timed out." : "Execution was cancelled."
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Guest exec {JobId} on {VmName} failed", job.Id, job.VmName);
            job.Finish(GuestExecStatus.Failed, null, ex.Message);
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void PurgeOld()
    {
        DateTime cutoff = DateTime.UtcNow - Retention;
        foreach (GuestExecJob job in _jobs.Values)
        {
            if (job.FinishedAt is { } finished && finished < cutoff)
                _jobs.TryRemove(job.Id, out _);
        }

        foreach (
            GuestExecJob surplus in _jobs
                .Values.Where(j => j.IsFinished)
                .OrderByDescending(j => j.FinishedAt)
                .Skip(MaxFinishedJobs)
        )
            _jobs.TryRemove(surplus.Id, out _);
    }
}
