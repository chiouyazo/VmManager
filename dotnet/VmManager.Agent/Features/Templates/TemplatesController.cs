using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace VmManager.Agent.Features.Templates;

/// <summary>Reusable VM templates (Proxmox): list, create from a VM, clone a VM from a template, delete.</summary>
[ApiController]
[Route("api/templates")]
[Authorize]
public sealed class TemplatesController : ControllerBase
{
    private readonly TemplateService _templates;
    private readonly AuthorizationService _authorization;

    public TemplatesController(TemplateService templates, AuthorizationService authorization)
    {
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(authorization);
        _templates = templates;
        _authorization = authorization;
    }

    [HttpGet]
    [ProducesResponseType(typeof(List<VmTemplate>), 200)]
    public IActionResult List()
    {
        if (!CanBrowse())
            return Forbid();
        return Ok(_templates.List());
    }

    [HttpGet("{reference}")]
    [ProducesResponseType(typeof(VmTemplate), 200)]
    [ProducesResponseType(404)]
    public IActionResult Get(string reference)
    {
        if (!CanBrowse())
            return Forbid();
        VmTemplate? template = _templates.Find(reference);
        return template == null ? NotFound() : Ok(template);
    }

    /// <summary>Turns a copy of an existing VM into a template. Runs as a background task.</summary>
    [HttpPost]
    [Authorize(Policy = Permission.TemplateManage)]
    [ProducesResponseType(typeof(TaskAccepted), 202)]
    public IActionResult Create([FromBody] CreateTemplateRequest request) =>
        Run(() => Accepted(_templates.CreateTemplate(request, User)));

    /// <summary>Creates a VM from a template (linked or full clone) with size, networks, labels and TTL.</summary>
    [HttpPost("{reference}/vms")]
    [Authorize(Policy = Permission.VmCreate)]
    [ProducesResponseType(typeof(TaskAccepted), 202)]
    public async Task<IActionResult> CreateVm(
        string reference,
        [FromBody] CreateVmFromTemplateRequest request
    )
    {
        try
        {
            return Accepted(await _templates.CreateVmAsync(reference, request, User));
        }
        catch (TemplateException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message });
        }
    }

    [HttpDelete("{reference}")]
    [Authorize(Policy = Permission.TemplateManage)]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Delete(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _templates.DeleteAsync(reference, User, cancellationToken)
                ? NoContent()
                : NotFound();
        }
        catch (TemplateException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message });
        }
    }

    private bool CanBrowse() =>
        _authorization.HasPermission(User, Permission.VmCreate)
        || _authorization.HasPermission(User, Permission.TemplateManage);

    private IActionResult Run(Func<IActionResult> action)
    {
        try
        {
            return action();
        }
        catch (TemplateException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message });
        }
    }
}
