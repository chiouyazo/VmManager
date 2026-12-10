using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Agent.Services;
using VmManager.Contracts.Models;

namespace VmManager.Agent.Controllers;

/// <summary>
/// Test environments: provision a VM from an image or template, run a script, and get a ready
/// snapshot. Non-admins only see and manage their own (or shared) environments.
/// </summary>
[ApiController]
[Route("api/environments")]
[Authorize(Policy = Permission.TestEnvManage)]
public class EnvironmentsController : ControllerBase
{
    private const int MaxWaitSeconds = 300;

    private readonly EnvironmentService _environments;

    public EnvironmentsController(EnvironmentService environments)
    {
        _environments = environments;
    }

    [HttpGet]
    [ProducesResponseType(typeof(List<EnvironmentView>), 200)]
    public async Task<IActionResult> List() => Ok(await _environments.ListAsync(User));

    [HttpGet("{key}")]
    [ProducesResponseType(typeof(EnvironmentView), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Get(string key)
    {
        if (
            _environments.Check(key, User, false, out EnvironmentMetadata? env)
            != EnvironmentAccess.Allowed
        )
            return NotFound();
        return Ok(await _environments.GetViewAsync(env!));
    }

    [HttpGet("{key}/log")]
    [Produces("text/plain")]
    public IActionResult GetLog(string key)
    {
        if (_environments.Check(key, User, false, out _) != EnvironmentAccess.Allowed)
            return NotFound();
        string? log = _environments.GetLogText(key);
        return log == null ? NotFound() : Content(log, "text/plain");
    }

    /// <summary>
    /// Long poll: returns 200 when the environment is Ready or Failed, or 202 with the current state
    /// when <c>timeoutSeconds</c> (default 60, max 300) pass first.
    /// </summary>
    [HttpGet("{key}/wait")]
    [ProducesResponseType(typeof(EnvironmentView), 200)]
    [ProducesResponseType(typeof(EnvironmentView), 202)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Wait(
        string key,
        [FromQuery] int timeoutSeconds = 60,
        CancellationToken cancellationToken = default
    )
    {
        if (_environments.Check(key, User, false, out _) != EnvironmentAccess.Allowed)
            return NotFound();

        TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, MaxWaitSeconds));
        EnvironmentView? view = await _environments.WaitAsync(key, timeout, cancellationToken);
        if (view == null)
            return NotFound();

        bool settled =
            view.Status
            is EnvironmentStatus.Ready
                or EnvironmentStatus.Expiring
                or EnvironmentStatus.Failed;
        return settled ? Ok(view) : Accepted(view);
    }

    [HttpPost]
    [ProducesResponseType(typeof(object), 202)]
    [ProducesResponseType(403)]
    public async Task<IActionResult> Provision([FromBody] EnvironmentProvisionRequest request)
    {
        ProvisionOutcome outcome = await _environments.ProvisionAsync(request, User);
        return Map(outcome);
    }

    /// <summary>Restores the "ready" snapshot and starts the VM again. Runs as a background task.</summary>
    [HttpPost("{key}/reset")]
    [ProducesResponseType(typeof(object), 202)]
    [ProducesResponseType(404)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> Reset(string key)
    {
        EnvironmentAccess access = _environments.Check(key, User, true, out _);
        if (access == EnvironmentAccess.NotFound)
            return NotFound();
        if (access == EnvironmentAccess.Forbidden)
            return Forbid();
        return Map(await _environments.ResetAsync(key));
    }

    /// <summary>Restarts a failed or interrupted provisioning from the stored request.</summary>
    [HttpPost("{key}/resume")]
    [ProducesResponseType(typeof(object), 202)]
    [ProducesResponseType(404)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> Resume(string key)
    {
        EnvironmentAccess access = _environments.Check(key, User, true, out _);
        if (access == EnvironmentAccess.NotFound)
            return NotFound();
        if (access == EnvironmentAccess.Forbidden)
            return Forbid();
        return Map(await _environments.ResumeAsync(key));
    }

    [HttpDelete("{key}")]
    [ProducesResponseType(204)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Delete(string key)
    {
        EnvironmentAccess access = _environments.Check(key, User, true, out _);
        if (access == EnvironmentAccess.NotFound)
            return NotFound();
        if (access == EnvironmentAccess.Forbidden)
            return Forbid();
        return await _environments.DeleteAsync(key) ? NoContent() : NotFound();
    }

    [HttpPost("{key}/extend")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public IActionResult Extend(string key, [FromBody] ExtendRequest body)
    {
        EnvironmentAccess access = _environments.Check(key, User, true, out _);
        if (access == EnvironmentAccess.NotFound)
            return NotFound();
        if (access == EnvironmentAccess.Forbidden)
            return Forbid();

        DateTime? expiresAt = _environments.Extend(key, body.Minutes);
        return expiresAt == null ? NotFound() : Ok(new { key, expiresAt });
    }

    private IActionResult Map(ProvisionOutcome outcome) =>
        outcome.Status switch
        {
            ProvisionStatus.Accepted => Accepted(
                new { key = outcome.Key, taskId = outcome.TaskId }
            ),
            ProvisionStatus.Reused => Ok(new { key = outcome.Key, reused = true }),
            ProvisionStatus.Conflict => Conflict(new { error = outcome.Message }),
            ProvisionStatus.Forbidden => StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = outcome.Message }
            ),
            _ => BadRequest(new { error = outcome.Message }),
        };

    public sealed class ExtendRequest
    {
        public int Minutes { get; set; }
    }
}
