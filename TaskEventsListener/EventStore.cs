using System.Collections.Concurrent;
using TaskManagement.Domain;

namespace TaskEventsListener;

/// <summary>
/// In-memory store of received events with a size limit.
/// When the limit is exceeded, the oldest events are evicted.
/// </summary>
public sealed class EventStore
{
    private const int MaxEvents = 1000;

    private readonly ConcurrentQueue<TaskChangedEvent> _events = new();

    /// <summary>Adds an event, evicting the oldest ones if needed.</summary>
    public void Add(TaskChangedEvent evt)
    {
        _events.Enqueue(evt);

        while (_events.Count > MaxEvents && _events.TryDequeue(out _)) { }
    }

    /// <summary>Returns all events in chronological order.</summary>
    public IReadOnlyCollection<TaskChangedEvent> GetAll() => _events.ToArray();

    /// <summary>Returns the events of a single task, in chronological order.</summary>
    public IReadOnlyList<TaskChangedEvent> GetByTaskId(Guid taskId) =>
        _events.Where(e => e.TaskId == taskId).ToArray();
}
