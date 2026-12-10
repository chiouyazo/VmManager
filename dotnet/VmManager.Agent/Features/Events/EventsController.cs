using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace VmManager.Agent.Features.Events;

/// <summary>Permission-filtered stream of VM, environment and pool events.</summary>
[ApiController]
[Route("api/events")]
[Authorize(Policy = AuthPolicies.VmViewAny)]
public sealed class EventsController : ControllerBase
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(
        JsonSerializerDefaults.Web
    );

    private readonly EventBus _bus;
    private readonly EventVisibility _visibility;

    public EventsController(EventBus bus, EventVisibility visibility)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(visibility);
        _bus = bus;
        _visibility = visibility;
    }

    /// <summary>
    /// Server-sent events. Each event has <c>id</c> (sequence number), <c>event</c> (type) and JSON data.
    /// Resume with <c>since</c> or the <c>Last-Event-ID</c> header. Filters: <c>type</c> (comma separated
    /// prefixes such as <c>env.</c>), <c>vm</c>, <c>env</c>, <c>pool</c>.
    /// </summary>
    [HttpGet]
    [Produces("text/event-stream")]
    public async Task Stream(
        [FromQuery] long? since,
        [FromQuery] string? type,
        [FromQuery] string? vm,
        [FromQuery] string? env,
        [FromQuery] string? pool,
        [FromHeader(Name = "Last-Event-ID")] string? lastEventId,
        CancellationToken cancellationToken
    )
    {
        long after = since ?? ParseLastEventId(lastEventId);
        Func<VmEvent, bool> filter = BuildFilter(type, vm, env, pool);

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
        await Response.WriteAsync(": connected\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        try
        {
            IAsyncEnumerator<VmEvent> events = _bus.StreamAsync(after, linked.Token)
                .GetAsyncEnumerator(linked.Token);
            Task<bool>? pending = null;

            while (!cancellationToken.IsCancellationRequested)
            {
                pending ??= events.MoveNextAsync().AsTask();
                using CancellationTokenSource delayCts =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task finished = await Task.WhenAny(
                    pending,
                    Task.Delay(HeartbeatInterval, delayCts.Token)
                );
                await delayCts.CancelAsync();

                if (finished != pending)
                {
                    await Response.WriteAsync(": heartbeat\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                    continue;
                }

                if (!await pending)
                    break;
                pending = null;

                VmEvent evt = events.Current;
                if (!_visibility.CanSee(User, evt) || !filter(evt))
                    continue;

                string data = JsonSerializer.Serialize(evt, Json);
                await Response.WriteAsync(
                    $"id: {evt.Id}\nevent: {evt.Type}\ndata: {data}\n\n",
                    cancellationToken
                );
                await Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected.
        }
        finally
        {
            await linked.CancelAsync();
        }
    }

    /// <summary>Returns buffered events after <c>since</c> as JSON, for clients that cannot hold an SSE connection.</summary>
    [HttpGet("recent")]
    [ProducesResponseType(typeof(List<VmEvent>), 200)]
    public IActionResult Recent(
        [FromQuery] long since = 0,
        [FromQuery] string? type = null,
        [FromQuery] string? vm = null,
        [FromQuery] string? env = null,
        [FromQuery] string? pool = null,
        [FromQuery] int limit = 200
    )
    {
        Func<VmEvent, bool> filter = BuildFilter(type, vm, env, pool);
        List<VmEvent> events = _bus.GetSince(since)
            .Where(e => _visibility.CanSee(User, e) && filter(e))
            .Take(Math.Clamp(limit, 1, 1000))
            .ToList();
        return Ok(events);
    }

    private long ParseLastEventId(string? header) =>
        long.TryParse(header, out long id) ? id : _bus.LastId;

    public static Func<VmEvent, bool> BuildFilter(
        string? type,
        string? vm,
        string? env,
        string? pool
    )
    {
        string[] prefixes = (type ?? "").Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );

        return evt =>
            (
                prefixes.Length == 0
                || prefixes.Any(p => evt.Type.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            )
            && (
                string.IsNullOrEmpty(vm)
                || string.Equals(evt.VmName, vm, StringComparison.OrdinalIgnoreCase)
            )
            && (
                string.IsNullOrEmpty(env)
                || string.Equals(evt.EnvironmentKey, env, StringComparison.OrdinalIgnoreCase)
            )
            && (
                string.IsNullOrEmpty(pool)
                || string.Equals(evt.PoolId, pool, StringComparison.OrdinalIgnoreCase)
            );
    }
}
