using System.Collections.Concurrent;
using TaskManagement.Domain;

namespace TaskEventsListener;

public sealed class EventStore
{
    private readonly ConcurrentQueue<TaskChangedEvent> _events = new();

    public void Add(TaskChangedEvent evt) => _events.Enqueue(evt);

    public IReadOnlyCollection<TaskChangedEvent> GetAll() => _events.ToArray();
}
