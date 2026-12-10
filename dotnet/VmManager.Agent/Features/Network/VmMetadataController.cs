using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Backends.Shared;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Network;

/// <summary>Single VM lookup, labels and TTL, named endpoints and network information.</summary>
[ApiController]
[Route("api/vms")]
[Authorize(Policy = AuthPolicies.VmViewAny)]
public sealed class VmMetadataController : ControllerBase
{
    private const int MaxProbePorts = 20;
    private const int ProbeParallelism = 5;
    private static readonly int[] DefaultProbePorts = [3389, 5985];

    private readonly VmQueryService _query;
    private readonly VmMetadataService _metadata;
    private readonly AuthorizationService _authorization;
    private readonly IVmIpResolver _ipResolver;
    private readonly SettingsService _settings;

    public VmMetadataController(
        VmQueryService query,
        VmMetadataService metadata,
        AuthorizationService authorization,
        IVmIpResolver ipResolver,
        SettingsService settings
    )
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(ipResolver);
        ArgumentNullException.ThrowIfNull(settings);
        _query = query;
        _metadata = metadata;
        _authorization = authorization;
        _ipResolver = ipResolver;
        _settings = settings;
    }

    /// <summary>Returns one VM including owner, labels, expiry and endpoints.</summary>
    [HttpGet("{name}")]
    [ProducesResponseType(typeof(VmInstance), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Get(string name)
    {
        VmInstance? vm = await _query.GetAsync(User, name);
        return vm == null ? NotFound() : Ok(vm);
    }

    [HttpGet("{name}/metadata")]
    [ProducesResponseType(typeof(VmMetadata), 200)]
    [ProducesResponseType(404)]
    public IActionResult GetMetadata(string name)
    {
        if (!_authorization.CanViewVm(User, name))
            return NotFound();
        return Ok(_metadata.Get(name));
    }

    /// <summary>
    /// Sets labels and/or the TTL of a VM. When a TTL is set the VM is deleted at expiry.
    /// Only the owner or an admin may change metadata.
    /// </summary>
    [HttpPut("{name}/metadata")]
    [ProducesResponseType(typeof(VmMetadata), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    public IActionResult UpdateMetadata(string name, [FromBody] UpdateVmMetadataRequest request)
    {
        if (!_authorization.CanViewVm(User, name))
            return NotFound();
        if (!_authorization.IsOwnerOrAdmin(User, name))
            return Forbid();

        try
        {
            return Ok(_metadata.Update(name, request, User));
        }
        catch (VmMetadataException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("{name}/endpoints")]
    [ProducesResponseType(typeof(List<VmEndpoint>), 200)]
    public IActionResult GetEndpoints(string name)
    {
        if (!_authorization.CanViewVm(User, name))
            return NotFound();
        return Ok(_metadata.Get(name).Endpoints);
    }

    /// <summary>Replaces the named endpoints (name, port, protocol) of a VM.</summary>
    [HttpPut("{name}/endpoints")]
    [ProducesResponseType(typeof(List<VmEndpoint>), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    public IActionResult SetEndpoints(string name, [FromBody] SetVmEndpointsRequest request)
    {
        if (!_authorization.CanViewVm(User, name))
            return NotFound();
        if (!_authorization.IsOwnerOrAdmin(User, name))
            return Forbid();
        if (_settings.Load().TunnelRegisteredEndpointsOnly && !User.IsInRole("Admin"))
            return Forbid();

        try
        {
            return Ok(_metadata.SetEndpoints(name, request.Endpoints).Endpoints);
        }
        catch (VmMetadataException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// IP addresses, DNS name and RDP proxy login of a VM. With <c>probe=true</c> the registered
    /// endpoints and the given <c>ports</c> are checked for reachability.
    /// </summary>
    [HttpGet("{name}/network")]
    [ProducesResponseType(typeof(VmNetworkInfo), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetNetwork(
        string name,
        [FromQuery] bool probe = false,
        [FromQuery] string? ports = null,
        [FromQuery] int timeoutMs = 1500,
        CancellationToken cancellationToken = default
    )
    {
        VmInstance? vm = await _query.GetAsync(User, name);
        if (vm == null)
            return NotFound();

        string? ip = await _ipResolver.ResolveIpAsync(name, cancellationToken);
        AppSettings settings = _settings.Load();
        string user = User.Identity?.Name ?? "";
        bool dns = !string.IsNullOrWhiteSpace(settings.RdpDomainSuffix);

        VmNetworkInfo info = new VmNetworkInfo
        {
            VmName = vm.Name,
            State = vm.State,
            IpAddress = ip,
            IpAddresses = ip == null ? [] : [ip],
            DnsName = dns ? $"{vm.Name}.{settings.RdpDomainSuffix.TrimStart('.')}" : null,
            RdpProxyUsername = dns ? "VM\\" + user : vm.Name + ":" + user,
            Endpoints = vm.Endpoints,
        };

        if (
            probe
            && ip != null
            && GuestNetworkPolicy.IsAllowed(ip, settings.EffectiveSecurity, out _)
        )
        {
            int timeout = Math.Clamp(timeoutMs, 100, 10000);
            List<(string Name, int Port)> targets = [];
            foreach (VmEndpoint endpoint in vm.Endpoints)
                targets.Add((endpoint.Name, endpoint.Port));
            List<int> extra = ParsePorts(ports)
                .Where(port => targets.TrueForAll(t => t.Port != port))
                .ToList();
            targets.AddRange(extra.Select(port => ("", port)));
            if (targets.Count == 0)
                targets.AddRange(DefaultProbePorts.Select(p => ("", p)));
            if (targets.Count > MaxProbePorts)
                return BadRequest(new { error = $"At most {MaxProbePorts} ports can be probed." });

            using SemaphoreSlim gate = new SemaphoreSlim(ProbeParallelism);
            VmPortProbeResult[] results = await Task.WhenAll(
                targets.Select(async t =>
                {
                    await gate.WaitAsync(cancellationToken);
                    int? latency;
                    try
                    {
                        latency = await PortProbe.ProbeAsync(
                            ip,
                            t.Port,
                            timeout,
                            cancellationToken
                        );
                    }
                    finally
                    {
                        gate.Release();
                    }
                    return new VmPortProbeResult
                    {
                        Name = t.Name,
                        Port = t.Port,
                        Open = latency != null,
                        LatencyMs = latency,
                    };
                })
            );
            info.Probes = [.. results];
        }

        return Ok(info);
    }

    private static IEnumerable<int> ParsePorts(string? ports) =>
        (ports ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, out int port) ? port : 0)
            .Where(port => port is >= 1 and <= 65535);
}
