using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace VmManager.Agent.Features.Guest;

/// <summary>Run commands and transfer files inside a running guest, and check guest readiness.</summary>
[ApiController]
[Route("api/vms/{name}")]
[Authorize]
public sealed class GuestController : ControllerBase
{
    private const int MaxWaitSeconds = 600;
    private const long MaxUploadBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan SsePollInterval = TimeSpan.FromMilliseconds(150);

    private static readonly JsonSerializerOptions SseJson = new JsonSerializerOptions(
        JsonSerializerDefaults.Web
    )
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly GuestExecManager _exec;
    private readonly GuestCredentialResolver _credentials;
    private readonly GuestShellSelector _selector;
    private readonly AuthorizationService _authorization;
    private readonly IVmBackend _backend;
    private readonly IVmIpResolver _ipResolver;
    private readonly GuestLimits _limits;
    private readonly SettingsService _settings;

    public GuestController(
        GuestExecManager exec,
        GuestCredentialResolver credentials,
        GuestShellSelector selector,
        AuthorizationService authorization,
        IVmBackend backend,
        IVmIpResolver ipResolver,
        GuestLimits limits,
        SettingsService settings
    )
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(settings);
        _limits = limits;
        _settings = settings;
        ArgumentNullException.ThrowIfNull(exec);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(ipResolver);
        _exec = exec;
        _credentials = credentials;
        _selector = selector;
        _authorization = authorization;
        _backend = backend;
        _ipResolver = ipResolver;
    }

    /// <summary>
    /// Starts a script or command in the guest. The call returns 202 with the job; read output with
    /// <c>GET exec/{id}?offset=</c> or stream it from <c>exec/{id}/stream</c>. With <c>wait=true</c>
    /// the call blocks until the job ends or <c>waitSeconds</c> pass.
    /// </summary>
    [HttpPost("exec")]
    [Authorize(Policy = Permission.VmExec)]
    [ProducesResponseType(typeof(GuestExecInfo), 200)]
    [ProducesResponseType(typeof(GuestExecInfo), 202)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> Exec(
        string name,
        [FromBody] GuestExecRequest request,
        CancellationToken cancellationToken
    )
    {
        if (!_authorization.CanAccessVm(User, name, Permission.VmExec))
            return Forbid();
        if (!await VmExistsAsync(name))
            return NotFound(new { error = $"VM '{name}' not found." });
        if (
            request.RunAs is { } runAs
            && (runAs.System || !string.IsNullOrEmpty(runAs.Username))
            && !_authorization.IsOwnerOrAdmin(User, name)
        )
            return Forbid();

        try
        {
            GuestExecJob job = await _exec.StartAsync(
                name,
                request,
                User.Identity?.Name ?? "",
                cancellationToken
            );

            if (!request.Wait)
                return Accepted($"/api/vms/{name}/exec/{job.Id}", GuestExecManager.ToInfo(job));

            int wait = Math.Clamp(request.WaitSeconds, 1, MaxWaitSeconds);
            await Task.WhenAny(
                job.Completion,
                Task.Delay(TimeSpan.FromSeconds(wait), cancellationToken)
            );

            GuestExecInfo info = GuestExecManager.ToInfo(job);
            info.Output = GuestExecManager.ReadOutput(job, 0);
            return job.IsFinished ? Ok(info) : Accepted($"/api/vms/{name}/exec/{job.Id}", info);
        }
        catch (GuestUnavailableException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (GuestLimitException ex)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("exec")]
    [Authorize(Policy = Permission.VmExec)]
    [ProducesResponseType(typeof(List<GuestExecInfo>), 200)]
    public IActionResult ListExec(string name)
    {
        if (!_authorization.CanAccessVm(User, name, Permission.VmExec))
            return Forbid();
        return Ok(_exec.ListForVm(name).Where(CanSee).Select(GuestExecManager.ToInfo).ToList());
    }

    /// <summary>Returns job status and the output from the given character offset. Use <c>nextOffset</c> to poll.</summary>
    [HttpGet("exec/{id}")]
    [Authorize(Policy = Permission.VmExec)]
    [ProducesResponseType(typeof(GuestExecOutput), 200)]
    [ProducesResponseType(404)]
    public IActionResult GetExec(
        string name,
        string id,
        [FromQuery] long offset = 0,
        [FromQuery] string stream = "all"
    )
    {
        GuestExecJob? job = FindJob(name, id);
        if (job == null)
            return NotFound();
        return Ok(GuestExecManager.ReadOutput(job, offset, stream));
    }

    [HttpGet("exec/{id}/info")]
    [Authorize(Policy = Permission.VmExec)]
    [ProducesResponseType(typeof(GuestExecInfo), 200)]
    [ProducesResponseType(404)]
    public IActionResult GetExecInfo(string name, string id)
    {
        GuestExecJob? job = FindJob(name, id);
        return job == null ? NotFound() : Ok(GuestExecManager.ToInfo(job));
    }

    /// <summary>
    /// Server-sent events: <c>output</c> events carry new text, a final <c>done</c> event the job info.
    /// Resume with <c>offset</c>.
    /// </summary>
    [HttpGet("exec/{id}/stream")]
    [Authorize(Policy = Permission.VmExec)]
    [Produces("text/event-stream")]
    public async Task StreamExec(
        string name,
        string id,
        [FromQuery] long offset = 0,
        CancellationToken cancellationToken = default
    )
    {
        GuestExecJob? job = FindJob(name, id);
        if (job == null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        long position = offset;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                bool finishedBefore = job.IsFinished;
                (string text, long next) = job.Output.Read(position);
                if (text.Length > 0)
                {
                    await WriteSseAsync(
                        "output",
                        new
                        {
                            offset = position,
                            nextOffset = next,
                            text,
                        },
                        cancellationToken
                    );
                    position = next;
                }

                if (finishedBefore)
                    break;
                await Task.Delay(SsePollInterval, cancellationToken);
            }

            await WriteSseAsync("done", GuestExecManager.ToInfo(job), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected.
        }
    }

    /// <summary>Cancels a running job. Output already produced stays readable.</summary>
    [HttpDelete("exec/{id}")]
    [Authorize(Policy = Permission.VmExec)]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public IActionResult CancelExec(string name, string id)
    {
        GuestExecJob? job = FindJob(name, id);
        if (job == null)
            return NotFound();
        job.Cancel();
        return NoContent();
    }

    /// <summary>
    /// Writes bytes to a guest file. <c>offset</c> 0 creates or truncates the file; a later offset must
    /// equal the current file length (chunked upload).
    /// </summary>
    [HttpPut("files")]
    [Authorize(Policy = Permission.VmFiles)]
    [RequestSizeLimit(MaxUploadBytes)]
    [ProducesResponseType(typeof(GuestFileInfo), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> PutFile(
        string name,
        [FromQuery] string path,
        [FromQuery] long offset = 0,
        CancellationToken cancellationToken = default
    )
    {
        if (!_authorization.CanAccessVm(User, name, Permission.VmFiles))
            return Forbid();
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "path is required." });

        using IDisposable? uploadLease = _limits.TryBeginUpload(
            User.Identity?.Name ?? "",
            _settings.Load().EffectiveSecurity.MaxConcurrentUploads
        );
        if (uploadLease == null)
            return StatusCode(
                StatusCodes.Status429TooManyRequests,
                new { error = "Too many concurrent uploads." }
            );

        try
        {
            (GuestTarget target, IGuestShell shell) = await OpenAsync(
                name,
                null,
                cancellationToken
            );
            int chunkSize = Math.Min(shell.MaxChunkBytes, GuestFileService.DefaultChunkBytes);
            byte[] buffer = new byte[chunkSize];
            long position = offset;
            bool wroteAny = false;

            while (true)
            {
                int filled = await ReadFullAsync(Request.Body, buffer, cancellationToken);
                if (filled == 0)
                    break;
                position = await GuestFileService.WriteChunkAsync(
                    shell,
                    target,
                    path,
                    position,
                    buffer.AsMemory(0, filled),
                    cancellationToken
                );
                wroteAny = true;
                if (filled < chunkSize)
                    break;
            }

            if (!wroteAny && offset == 0)
                await GuestFileService.WriteChunkAsync(
                    shell,
                    target,
                    path,
                    0,
                    ReadOnlyMemory<byte>.Empty,
                    cancellationToken
                );

            return Ok(await GuestFileService.StatAsync(shell, target, path, cancellationToken));
        }
        catch (GuestVmNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (GuestUnavailableException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (GuestFileOffsetException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is GuestFileException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Downloads a guest file or a byte range of it (<c>offset</c>, <c>length</c>).</summary>
    [HttpGet("files")]
    [Authorize(Policy = Permission.VmFiles)]
    [Produces("application/octet-stream")]
    [ProducesResponseType(200)]
    [ProducesResponseType(404)]
    public async Task GetFile(
        string name,
        [FromQuery] string path,
        [FromQuery] long offset = 0,
        [FromQuery] long? length = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!_authorization.CanAccessVm(User, name, Permission.VmFiles))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        try
        {
            (GuestTarget target, IGuestShell shell) = await OpenAsync(
                name,
                null,
                cancellationToken
            );
            GuestFileInfo info = await GuestFileService.StatAsync(
                shell,
                target,
                path,
                cancellationToken
            );
            if (!info.Exists)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (info.IsDirectory)
            {
                Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            long start = Math.Clamp(offset, 0, info.Size);
            long end = length is { } l ? Math.Min(info.Size, start + Math.Max(0, l)) : info.Size;

            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = "application/octet-stream";
            Response.ContentLength = end - start;
            Response.Headers["X-Guest-File-Size"] = info.Size.ToString(
                System.Globalization.CultureInfo.InvariantCulture
            );

            int chunkSize = Math.Min(shell.MaxChunkBytes, GuestFileService.DefaultChunkBytes);
            long position = start;
            while (position < end)
            {
                int want = (int)Math.Min(chunkSize, end - position);
                byte[] chunk = await GuestFileService.ReadChunkAsync(
                    shell,
                    target,
                    path,
                    position,
                    want,
                    cancellationToken
                );
                if (chunk.Length == 0)
                    break;
                await Response.Body.WriteAsync(chunk, cancellationToken);
                position += chunk.Length;
            }
        }
        catch (GuestVmNotFoundException)
        {
            if (!Response.HasStarted)
                Response.StatusCode = StatusCodes.Status404NotFound;
        }
        catch (GuestUnavailableException)
        {
            if (!Response.HasStarted)
                Response.StatusCode = StatusCodes.Status409Conflict;
        }
        catch (OperationCanceledException)
        {
            // Client disconnected.
        }
    }

    [HttpGet("files/stat")]
    [Authorize(Policy = Permission.VmFiles)]
    [ProducesResponseType(typeof(GuestFileInfo), 200)]
    public async Task<IActionResult> StatFile(
        string name,
        [FromQuery] string path,
        CancellationToken cancellationToken
    )
    {
        if (!_authorization.CanAccessVm(User, name, Permission.VmFiles))
            return Forbid();

        return await GuardAsync(async () =>
        {
            (GuestTarget target, IGuestShell shell) = await OpenAsync(
                name,
                null,
                cancellationToken
            );
            return Ok(await GuestFileService.StatAsync(shell, target, path, cancellationToken));
        });
    }

    [HttpGet("files/list")]
    [Authorize(Policy = Permission.VmFiles)]
    [ProducesResponseType(typeof(List<GuestFileInfo>), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> ListFiles(
        string name,
        [FromQuery] string path,
        CancellationToken cancellationToken
    )
    {
        if (!_authorization.CanAccessVm(User, name, Permission.VmFiles))
            return Forbid();

        return await GuardAsync(async () =>
        {
            (GuestTarget target, IGuestShell shell) = await OpenAsync(
                name,
                null,
                cancellationToken
            );
            return Ok(await GuestFileService.ListAsync(shell, target, path, cancellationToken));
        });
    }

    [HttpDelete("files")]
    [Authorize(Policy = Permission.VmFiles)]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> DeleteFile(
        string name,
        [FromQuery] string path,
        CancellationToken cancellationToken
    )
    {
        if (!_authorization.CanAccessVm(User, name, Permission.VmFiles))
            return Forbid();

        return await GuardAsync(async () =>
        {
            (GuestTarget target, IGuestShell shell) = await OpenAsync(
                name,
                null,
                cancellationToken
            );
            await GuestFileService.DeleteAsync(shell, target, path, cancellationToken);
            return NoContent();
        });
    }

    /// <summary>
    /// Reports whether a VM is running, has an IP and a reachable guest control channel (WinRM or
    /// QEMU guest agent).
    /// </summary>
    [HttpGet("ready")]
    [ProducesResponseType(typeof(VmReadyInfo), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Ready(string name, CancellationToken cancellationToken)
    {
        if (!_authorization.CanViewVm(User, name))
            return NotFound();

        List<VmInstance> vms = await _backend.GetVmsAsync();
        VmInstance? vm = vms.FirstOrDefault(v =>
            string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)
        );
        if (vm == null)
            return NotFound();

        VmReadyInfo info = new VmReadyInfo
        {
            VmName = vm.Name,
            State = vm.State,
            Running = vm.IsRunning,
        };

        if (!vm.IsRunning)
        {
            info.Message = "VM is not running.";
            return Ok(info);
        }

        info.IpAddress = await _ipResolver.ResolveIpAsync(name, cancellationToken);
        if (string.IsNullOrEmpty(info.IpAddress))
        {
            info.Message = "VM has no IP address yet.";
            return Ok(info);
        }

        GuestTarget target;
        try
        {
            target = await _credentials.ResolveAsync(
                name,
                User.Identity?.Name ?? "",
                null,
                cancellationToken
            );
        }
        catch (GuestUnavailableException ex)
        {
            info.Message = ex.Message;
            return Ok(info);
        }
        Task<bool> rdp = PortProbe.IsOpenAsync(info.IpAddress, 3389, 1500, cancellationToken);
        Dictionary<string, Task<bool>> channels = _selector.Shells.ToDictionary(
            s => s.Name,
            s => s.IsAvailableAsync(target, cancellationToken)
        );
        await Task.WhenAll(channels.Values.Append(rdp));

        info.RdpReachable = rdp.Result;
        info.WinRmReachable = channels.Any(c => c.Key != "qga" && c.Value.Result);
        info.GuestAgentAvailable = channels.TryGetValue("qga", out Task<bool>? qga) && qga.Result;
        info.Ready = channels.Values.Any(c => c.Result);
        info.Message = info.Ready ? null : "No guest control channel is reachable yet.";
        return Ok(info);
    }

    private async Task<bool> VmExistsAsync(string name)
    {
        List<VmInstance> vms = await _backend.GetVmsAsync();
        return vms.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private bool CanSee(GuestExecJob job) =>
        User.IsInRole("Admin")
        || _authorization.IsTrustedService(User)
        || string.Equals(job.Owner, User.Identity?.Name, StringComparison.OrdinalIgnoreCase)
        || _authorization.IsOwner(User, job.VmName);

    private GuestExecJob? FindJob(string name, string id)
    {
        GuestExecJob? job = _exec.Get(id);
        if (
            job == null
            || !string.Equals(job.VmName, name, StringComparison.OrdinalIgnoreCase)
            || !_authorization.CanAccessVm(User, name, Permission.VmExec)
            || !CanSee(job)
        )
            return null;
        return job;
    }

    private async Task<(GuestTarget Target, IGuestShell Shell)> OpenAsync(
        string vmName,
        string? transport,
        CancellationToken cancellationToken
    )
    {
        if (!await VmExistsAsync(vmName))
            throw new GuestVmNotFoundException(vmName);

        GuestTarget target = await _credentials.ResolveAsync(
            vmName,
            User.Identity?.Name ?? "",
            null,
            cancellationToken
        );
        IGuestShell shell = await _selector.SelectAsync(target, transport, cancellationToken);
        return (target, shell);
    }

    private async Task<IActionResult> GuardAsync(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (GuestVmNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (GuestUnavailableException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (FileNotFoundException ex)
        {
            return NotFound(new { error = $"Not found: {ex.Message}" });
        }
        catch (Exception ex) when (ex is GuestFileException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    private async Task WriteSseAsync(
        string eventName,
        object data,
        CancellationToken cancellationToken
    )
    {
        string payload = JsonSerializer.Serialize(data, SseJson);
        await Response.WriteAsync($"event: {eventName}\ndata: {payload}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    private static async Task<int> ReadFullAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken
    )
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }
}
