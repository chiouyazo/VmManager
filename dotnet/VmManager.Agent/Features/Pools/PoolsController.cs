using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace VmManager.Agent.Features.Pools;

/// <summary>Warm VM pools: definitions, claiming a ready VM, and stock metrics.</summary>
[ApiController]
[Route("api/pools")]
[Authorize]
public sealed class PoolsController : ControllerBase
{
    private readonly PoolService _pools;
    private readonly AuthorizationService _authorization;

    public PoolsController(PoolService pools, AuthorizationService authorization)
    {
        ArgumentNullException.ThrowIfNull(pools);
        ArgumentNullException.ThrowIfNull(authorization);
        _pools = pools;
        _authorization = authorization;
    }

    [HttpGet]
    [ProducesResponseType(typeof(List<PoolDefinition>), 200)]
    public IActionResult List() => CanRead() ? Ok(_pools.List()) : Forbid();

    [HttpGet("{id}")]
    [ProducesResponseType(typeof(PoolDefinition), 200)]
    [ProducesResponseType(404)]
    public IActionResult Get(string id)
    {
        if (!CanRead())
            return Forbid();
        PoolDefinition? pool = _pools.Get(id);
        return pool == null ? NotFound() : Ok(pool);
    }

    [HttpPost]
    [Authorize(Policy = Permission.PoolManage)]
    [ProducesResponseType(typeof(PoolDefinition), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(409)]
    public IActionResult Create([FromBody] PoolDefinition pool) =>
        Run(() =>
        {
            PoolDefinition saved = _pools.Save(pool, create: true, User.IsInRole("Admin"));
            return Created($"/api/pools/{saved.Id}", saved);
        });

    [HttpPut("{id}")]
    [Authorize(Policy = Permission.PoolManage)]
    [ProducesResponseType(typeof(PoolDefinition), 200)]
    [ProducesResponseType(404)]
    public IActionResult Update(string id, [FromBody] PoolDefinition pool)
    {
        if (_pools.Get(id) == null)
            return NotFound();
        pool.Id = id;
        return Run(() => Ok(_pools.Save(pool, create: false, User.IsInRole("Admin"))));
    }

    /// <summary>Deletes the pool. Idle (warming and ready) VMs are deleted unless <c>deleteVms=false</c>; claimed VMs stay.</summary>
    [HttpDelete("{id}")]
    [Authorize(Policy = Permission.PoolManage)]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Delete(string id, [FromQuery] bool deleteVms = true) =>
        await _pools.DeleteAsync(id, deleteVms) ? NoContent() : NotFound();

    /// <summary>
    /// Takes a ready VM from the pool, sets its owner, TTL and labels and returns it. With
    /// <c>waitSeconds</c> the call waits for stock; otherwise an empty pool answers 409.
    /// </summary>
    [HttpPost("{id}/claim")]
    [Authorize(Policy = Permission.PoolClaim)]
    [ProducesResponseType(typeof(ClaimPoolResponse), 200)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> Claim(
        string id,
        [FromBody] ClaimPoolRequest? request,
        CancellationToken cancellationToken
    )
    {
        try
        {
            ClaimPoolResponse response = await _pools.ClaimAsync(
                id,
                request ?? new ClaimPoolRequest(),
                User,
                cancellationToken
            );
            return Ok(response);
        }
        catch (PoolException ex)
        {
            if (ex.StatusCode == 409)
                Response.Headers.RetryAfter = "5";
            return StatusCode(ex.StatusCode, new { error = ex.Message });
        }
        catch (TemplateException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message });
        }
    }

    [HttpGet("{id}/metrics")]
    [ProducesResponseType(typeof(PoolMetrics), 200)]
    [ProducesResponseType(404)]
    public IActionResult Metrics(string id)
    {
        if (!CanRead())
            return Forbid();
        return _pools.Get(id) == null ? NotFound() : Ok(_pools.GetMetrics(id));
    }

    [HttpGet("metrics")]
    [ProducesResponseType(typeof(List<PoolMetrics>), 200)]
    public IActionResult AllMetrics() =>
        CanRead() ? Ok(_pools.List().Select(p => _pools.GetMetrics(p.Id)).ToList()) : Forbid();

    [HttpGet("{id}/vms")]
    [Authorize(Policy = Permission.PoolManage)]
    [ProducesResponseType(typeof(List<PoolVmInfo>), 200)]
    public IActionResult Vms(string id) => Ok(_pools.GetVms(id));

    /// <summary>Wakes the warming service immediately instead of waiting for the next pass.</summary>
    [HttpPost("{id}/replenish")]
    [Authorize(Policy = Permission.PoolManage)]
    [ProducesResponseType(202)]
    public IActionResult Replenish(string id)
    {
        if (_pools.Get(id) == null)
            return NotFound();
        _pools.RequestReplenish();
        return Accepted();
    }

    private bool CanRead() =>
        _authorization.HasPermission(User, Permission.PoolClaim)
        || _authorization.HasPermission(User, Permission.PoolManage);

    private IActionResult Run(Func<IActionResult> action)
    {
        try
        {
            return action();
        }
        catch (PoolException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message });
        }
    }
}
