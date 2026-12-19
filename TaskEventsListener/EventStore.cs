using System.Collections.Concurrent;
using TaskManagement.Domain;

namespace TaskEventsListener;

/// <summary>
/// In-memory хранилище полученных событий с ограничением размера.
/// При превышении лимита старые события вытесняются.
/// </summary>
public sealed class EventStore
{
    private const int MaxEvents = 1000;

    private readonly ConcurrentQueue<TaskChangedEvent> _events = new();

    /// <summary>Добавляет событие, при необходимости вытесняя самые старые.</summary>
    public void Add(TaskChangedEvent evt)
    {
        _events.Enqueue(evt);

        while (_events.Count > MaxEvents && _events.TryDequeue(out _)) { }
    }

    /// <summary>Возвращает все события в хронологическом порядке.</summary>
    public IReadOnlyCollection<TaskChangedEvent> GetAll() => _events.ToArray();
}