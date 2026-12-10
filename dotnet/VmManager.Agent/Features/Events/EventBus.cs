using System.Collections.Concurrent;
using System.Threading.Channels;

namespace VmManager.Agent.Features.Events;

public sealed class EventSubscription : IDisposable
{
    private readonly Action _onDispose;

    internal EventSubscription(Channel<VmEvent> channel, Action onDispose)
    {
        Channel = channel;
        _onDispose = onDispose;
    }

    internal Channel<VmEvent> Channel { get; }

    public ChannelReader<VmEvent> Reader => Channel.Reader;

    public void Dispose() => _onDispose();
}

/// <summary>In-memory event log with live subscriptions. Keeps the most recent events for replay.</summary>
public sealed class EventBus
{
    public const int Capacity = 5000;
    private const int SubscriberBuffer = 1000;

    private readonly object _lock = new object();
    private readonly LinkedList<VmEvent> _buffer = new LinkedList<VmEvent>();
    private readonly ConcurrentDictionary<Guid, EventSubscription> _subscribers =
        new ConcurrentDictionary<Guid, EventSubscription>();
    private readonly TimeProvider _time;
    private long _nextId = 1;

    public EventBus(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public long LastId
    {
        get
        {
            lock (_lock)
            {
                return _nextId - 1;
            }
        }
    }

    public VmEvent Publish(VmEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        lock (_lock)
        {
            evt.Id = _nextId++;
            evt.Time = _time.GetUtcNow().UtcDateTime;
            _buffer.AddLast(evt);
            while (_buffer.Count > Capacity)
                _buffer.RemoveFirst();
        }

        foreach (EventSubscription subscription in _subscribers.Values)
            subscription.Channel.Writer.TryWrite(evt);
        return evt;
    }

    public List<VmEvent> GetSince(long afterId)
    {
        lock (_lock)
        {
            return _buffer.Where(e => e.Id > afterId).ToList();
        }
    }

    public EventSubscription Subscribe()
    {
        Guid id = Guid.NewGuid();
        Channel<VmEvent> channel = Channel.CreateBounded<VmEvent>(
            new BoundedChannelOptions(SubscriberBuffer)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            }
        );
        EventSubscription subscription = new EventSubscription(
            channel,
            () =>
            {
                _subscribers.TryRemove(id, out _);
                channel.Writer.TryComplete();
            }
        );
        _subscribers[id] = subscription;
        return subscription;
    }

    /// <summary>Streams events after <paramref name="afterId"/>, then live events, until cancelled.</summary>
    public async IAsyncEnumerable<VmEvent> StreamAsync(
        long afterId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        using EventSubscription subscription = Subscribe();
        long last = afterId;
        foreach (VmEvent replay in GetSince(afterId))
        {
            last = replay.Id;
            yield return replay;
        }

        while (await subscription.Reader.WaitToReadAsync(cancellationToken))
        {
            while (subscription.Reader.TryRead(out VmEvent? live))
            {
                if (live.Id > last)
                {
                    last = live.Id;
                    yield return live;
                }
            }
        }
    }

    /// <summary>Waits for an event matching <paramref name="predicate"/>. Returns null on timeout.</summary>
    public async Task<VmEvent?> WaitForAsync(
        Func<VmEvent, bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(predicate);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        cts.CancelAfter(timeout);
        try
        {
            await foreach (VmEvent evt in StreamAsync(LastId, cts.Token))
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
}
