using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Agent.Services;

namespace VmManager.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class StatusController : ControllerBase
{
    private readonly IVmBackend _vmBackend;
    private readonly SettingsService _settings;
    private readonly AuthorizationService _authorization;

    public StatusController(
        IVmBackend vmBackend,
        SettingsService settings,
        AuthorizationService authorization
    )
    {
        ArgumentNullException.ThrowIfNull(vmBackend);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(authorization);
        _vmBackend = vmBackend;
        _settings = settings;
        _authorization = authorization;
    }

    /// <summary>Get agent health status, version and security warnings.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(object), 200)]
    public IActionResult GetStatus()
    {
        string version =
            Assembly
                .GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion
            ?? "unknown";

        string backend = OperatingSystem.IsWindows() ? "HyperV" : "KVM";

        return Ok(
            new
            {
                status = "healthy",
                version,
                backend,
                timestamp = DateTimeOffset.UtcNow,
                warnings = GetWarnings(),
            }
        );
    }

    [HttpGet("troubleshoot")]
    [Authorize(Policy = Permission.MonitoringView)]
    [ProducesResponseType(typeof(object), 200)]
    public async Task<IActionResult> Troubleshoot()
    {
        string? report = await _vmBackend.TroubleshootAsync();
        if (report == null)
            return Ok(new { report = "Troubleshooting is not available for this backend." });

        return Ok(new { report });
    }

    /// <summary>Get the count of currently active RDP sessions.</summary>
    [HttpGet("rdp-sessions/active-count")]
    [ProducesResponseType(typeof(object), 200)]
    public IActionResult GetActiveRdpSessionCount([FromServices] RdpSessionStore sessionStore)
    {
        int count = sessionStore.GetAllSessions().Count(s => s.State == RdpSessionState.Active);
        return Ok(new { count });
    }

    /// <summary>Cancel a running background task by its ID. Only the starter of a task or an admin may cancel it.</summary>
    [HttpPost("tasks/{taskId}/cancel")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public IActionResult CancelTask(string taskId, [FromServices] BackgroundTaskManager taskManager)
    {
        IBackgroundTask? task = taskManager
            .GetAllTasks()
            .FirstOrDefault(t => t.Id == taskId && CanSee(t));
        if (task == null)
            return NotFound(new { error = "Task not found" });

        task.Cancel();
        return NoContent();
    }

    /// <summary>List the caller's background tasks with their current progress and status. Admins see all tasks.</summary>
    [HttpGet("tasks")]
    [ProducesResponseType(typeof(object), 200)]
    public IActionResult GetTasks([FromServices] BackgroundTaskManager taskManager)
    {
        IEnumerable<IBackgroundTask> tasks = taskManager.GetAllTasks().Where(CanSee);
        return Ok(
            tasks.Select(t => new
            {
                t.Id,
                t.Title,
                t.Status,
                t.Progress,
                t.IsComplete,
                t.IsFailed,
                t.IsCancelled,
                t.ErrorMessage,
            })
        );
    }

    private bool CanSee(IBackgroundTask task) =>
        User.IsInRole("Admin")
        || _authorization.IsTrustedService(User)
        || (
            !string.IsNullOrEmpty(task.Username)
            && string.Equals(task.Username, User.Identity?.Name, StringComparison.OrdinalIgnoreCase)
        );

    private List<string> GetWarnings()
    {
        List<string> warnings = [];
        AppSettings settings = _settings.Load();
        if (settings.DefaultVmPassword == SecuritySettings.DefaultGuestPassword)
            warnings.Add(
                "DefaultVmPassword is still the factory default. Change it in the settings."
            );
        if (!settings.EffectiveSecurity.WinRmUseHttps && User.IsInRole("Admin"))
            warnings.Add(
                "WinRM guest control uses unencrypted HTTP. Enable Security.WinRmUseHttps."
            );
        return warnings;
    }
}
