using AI.HumanCollaboration.Abstractions.Contracts;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.Core.TaskManagement;

/// <summary>Thread-safe in-process event fan-out. Subscriber exceptions never break task execution.</summary>
public sealed class TaskEventBus : ITaskEventBus
{
    private readonly object _sync = new();
    private readonly List<Action<TaskEvent>> _handlers = [];
    private readonly ILogger<TaskEventBus>? _logger;

    public TaskEventBus(ILogger<TaskEventBus>? logger = null) => _logger = logger;

    public IDisposable Subscribe(Action<TaskEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_sync)
        {
            _handlers.Add(handler);
        }

        return new Subscription(this, handler);
    }

    public void Publish(TaskEvent taskEvent)
    {
        Action<TaskEvent>[] snapshot;
        lock (_sync)
        {
            snapshot = _handlers.ToArray();
        }

        foreach (var handler in snapshot)
        {
            try
            {
                handler(taskEvent);
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Task event subscriber failed for {EventType} on {TaskId}", taskEvent.Type, taskEvent.TaskId);
            }
        }
    }

    private void Remove(Action<TaskEvent> handler)
    {
        lock (_sync)
        {
            _handlers.Remove(handler);
        }
    }

    private sealed class Subscription : IDisposable
    {
        private readonly TaskEventBus _bus;
        private Action<TaskEvent>? _handler;

        public Subscription(TaskEventBus bus, Action<TaskEvent> handler)
        {
            _bus = bus;
            _handler = handler;
        }

        public void Dispose()
        {
            var handler = Interlocked.Exchange(ref _handler, null);
            if (handler is not null)
            {
                _bus.Remove(handler);
            }
        }
    }
}
