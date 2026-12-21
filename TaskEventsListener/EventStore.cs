using TaskManagement.Domain;

namespace TaskEventsListener;

/// <summary>
/// In-memory store of received events with a size limit.
/// When the limit is exceeded, the oldest events are evicted.
///
/// Idempotent: delivery is at-least-once, so the same event (identified by its
/// <see cref="TaskChangedEvent.EventId"/>) can arrive again — on a requeue after a
/// failed ack, or when the outbox retried a publish whose confirmation was lost.
/// Such a redelivery is ignored instead of being stored a second time.
/// The store is bounded, so the dedup window equals the store capacity: an event
/// evicted long ago can be stored again, which is acceptable for a capped cache.
/// </summary>
public sealed class EventStore
{
    private const int MaxEvents = 1000;

    private readonly object _gate = new();
    private readonly Queue<TaskChangedEvent> _events = new();
    private readonly HashSet<Guid> _seenEventIds = new();

    /// <summary>
    /// Adds an event, evicting the oldest ones if needed.
    /// Returns false when the event was already stored (a duplicate redelivery).
    /// </summary>
    public bool Add(TaskChangedEvent evt)
    {
        lock (_gate)
        {
            if (!_seenEventIds.Add(evt.EventId))
            {
                return false; // duplicate: already recorded, ignore
            }

            _events.Enqueue(evt);
            while (_events.Count > MaxEvents && _events.TryDequeue(out var evicted))
            {
                _seenEventIds.Remove(evicted.EventId);
            }

            return true;
        }
    }

    /// <summary>Returns all events in chronological order.</summary>
    public IReadOnlyCollection<TaskChangedEvent> GetAll()
    {
        lock (_gate)
        {
            return _events.ToArray();
        }
    }

    /// <summary>Returns the events of a single task, in chronological order.</summary>
    public IReadOnlyList<TaskChangedEvent> GetByTaskId(Guid taskId)
    {
        lock (_gate)
        {
            return _events.Where(e => e.TaskId == taskId).ToArray();
        }
    }
}
