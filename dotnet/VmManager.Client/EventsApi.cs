using System.Runtime.CompilerServices;
using System.Text.Json;

namespace VmManager.Client;

/// <summary>Filter for the event stream.</summary>
public sealed class EventFilter
{
    /// <summary>Event type prefixes, for example <c>env.</c> or <c>vm.state</c>.</summary>
    public List<string> Types { get; } = [];

    public string? VmName { get; set; }
    public string? EnvironmentKey { get; set; }
    public string? PoolId { get; set; }
}

public sealed class EventsApi
{
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly ApiTransport _t;

    internal EventsApi(ApiTransport transport)
    {
        _t = transport;
    }

    /// <summary>Streams events over SSE until cancelled or the connection ends.</summary>
    public async IAsyncEnumerable<VmEvent> StreamAsync(
        EventFilter? filter = null,
        long? sinceId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        await foreach (
            SseMessage message in _t.ReadSseAsync(
                BuildPath("api/events", filter, sinceId),
                cancellationToken
            )
        )
        {
            VmEvent? evt = JsonSerializer.Deserialize<VmEvent>(message.Data, ApiTransport.Json);
            if (evt != null)
                yield return evt;
        }
    }

    /// <summary>Like <see cref="StreamAsync"/> but reconnects with backoff and resumes after the last event id.</summary>
    public async IAsyncEnumerable<VmEvent> WatchAsync(
        EventFilter? filter = null,
        long? sinceId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        long? last = sinceId;
        TimeSpan delay = TimeSpan.FromSeconds(1);

        while (!cancellationToken.IsCancellationRequested)
        {
            IAsyncEnumerator<VmEvent> enumerator = StreamAsync(filter, last, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    VmEvent evt;
                    try
                    {
                        if (!await enumerator.MoveNextAsync())
                            break;
                        evt = enumerator.Current;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException)
                    {
                        break;
                    }

                    last = evt.Id;
                    delay = TimeSpan.FromSeconds(1);
                    yield return evt;
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }

            await Task.Delay(delay, cancellationToken);
            delay = TimeSpan.FromSeconds(
                Math.Min(MaxReconnectDelay.TotalSeconds, delay.TotalSeconds * 2)
            );
        }
    }

    /// <summary>Returns buffered events after <paramref name="sinceId"/> without holding a connection.</summary>
    public Task<List<VmEvent>> GetRecentAsync(
        long sinceId = 0,
        EventFilter? filter = null,
        CancellationToken cancellationToken = default
    ) =>
        _t.GetAsync<List<VmEvent>>(
            BuildPath("api/events/recent", filter, sinceId),
            cancellationToken
        );

    /// <summary>Waits for an event matching the predicate. Returns null when the timeout elapses first.</summary>
    public async Task<VmEvent?> WaitForAsync(
        Func<VmEvent, bool> predicate,
        TimeSpan timeout,
        EventFilter? filter = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(predicate);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        cts.CancelAfter(timeout);

        try
        {
            await foreach (VmEvent evt in StreamAsync(filter, null, cts.Token))
            {
                VmEvent? match = predicate(evt) ? evt : null;
                if (match != null)
                    return match;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        return null;
    }

    private static string BuildPath(string basePath, EventFilter? filter, long? sinceId)
    {
        List<string> query = [];
        if (sinceId != null)
            query.Add("since=" + sinceId.Value);
        if (filter != null)
        {
            if (filter.Types.Count > 0)
                query.Add("type=" + ApiTransport.Escape(string.Join(",", filter.Types)));
            if (!string.IsNullOrEmpty(filter.VmName))
                query.Add("vm=" + ApiTransport.Escape(filter.VmName));
            if (!string.IsNullOrEmpty(filter.EnvironmentKey))
                query.Add("env=" + ApiTransport.Escape(filter.EnvironmentKey));
            if (!string.IsNullOrEmpty(filter.PoolId))
                query.Add("pool=" + ApiTransport.Escape(filter.PoolId));
        }
        return query.Count == 0 ? basePath : basePath + "?" + string.Join("&", query);
    }
}
