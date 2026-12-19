using System.Collections.Concurrent;
using Zoon.Sdk.Contracts;

namespace Zoon.Core.Events;

public sealed class EventBus : IEventBus
{
    private readonly ConcurrentDictionary<Type, List<Delegate>> _handlers = new();
    private readonly Lock _lock = new();

    public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_lock)
        {
            var list = _handlers.GetOrAdd(typeof(TEvent), _ => []);
            list.Add(handler);
        }

        return new Subscription(() => Unsubscribe(handler));
    }

    public void Publish<TEvent>(TEvent message) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(message);

        Delegate[] snapshot;
        lock (_lock)
        {
            if (!_handlers.TryGetValue(typeof(TEvent), out var list) || list.Count == 0)
            {
                return;
            }

            snapshot = list.ToArray();
        }

        foreach (var del in snapshot)
        {
            if (del is Action<TEvent> typed)
            {
                typed(message);
            }
        }
    }

    private void Unsubscribe<TEvent>(Action<TEvent> handler) where TEvent : class
    {
        lock (_lock)
        {
            if (_handlers.TryGetValue(typeof(TEvent), out var list))
            {
                list.Remove(handler);
            }
        }
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            dispose();
        }
    }
}
