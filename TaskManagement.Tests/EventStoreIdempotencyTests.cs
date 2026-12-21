using TaskEventsListener;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Tests for the idempotency of the listener EventStore.
///
/// Delivery is at-least-once: a redelivery of the same event (same
/// <see cref="TaskChangedEvent.EventId"/>) must not be stored twice, otherwise the
/// history endpoint would show duplicated entries and the in-memory cap would be
/// consumed by repeats. Dedup is keyed on EventId — not on TaskId — so several
/// distinct events of the same task are all kept.
/// </summary>
public sealed class EventStoreIdempotencyTests
{
    private static readonly Guid TaskId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherTaskId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static TaskChangedEvent MakeEvent(Guid eventId, Guid taskId, string title) =>
        new(taskId, "Updated", title, UserTaskStatus.New, DateTime.UtcNow) { EventId = eventId };

    [Fact]
    public void Add_FirstTime_ReturnsTrue()
    {
        var store = new EventStore();

        var added = store.Add(MakeEvent(Guid.NewGuid(), TaskId, "first"));

        Assert.True(added);
        Assert.Single(store.GetAll());
    }

    [Fact]
    public void Add_SameEventIdTwice_SecondIsRejected_NotStoredTwice()
    {
        var store = new EventStore();
        var eventId = Guid.NewGuid();

        Assert.True(store.Add(MakeEvent(eventId, TaskId, "original")));
        Assert.False(store.Add(MakeEvent(eventId, TaskId, "redelivery")));

        var all = store.GetAll();
        Assert.Single(all);

        // the original payload is preserved; the duplicate is fully ignored
        Assert.Equal("original", all.Single().Title);
    }

    [Fact]
    public void Add_DistinctEventIdsForSameTask_BothStored()
    {
        // dedup must key on EventId, not TaskId: two different changes to the
        // same task are two independent events and must both be kept.
        var store = new EventStore();

        Assert.True(store.Add(MakeEvent(Guid.NewGuid(), TaskId, "created")));
        Assert.True(store.Add(MakeEvent(Guid.NewGuid(), TaskId, "updated")));

        var byTask = store.GetByTaskId(TaskId);
        Assert.Equal(2, byTask.Count);
    }

    [Fact]
    public void Add_RedeliveryOfOneEvent_OtherTaskEventsUntouched()
    {
        var store = new EventStore();
        var redelivered = Guid.NewGuid();

        store.Add(MakeEvent(redelivered, TaskId, "a"));
        store.Add(MakeEvent(Guid.NewGuid(), OtherTaskId, "b"));
        Assert.False(store.Add(MakeEvent(redelivered, TaskId, "a-again")));

        Assert.Single(store.GetByTaskId(TaskId));
        Assert.Single(store.GetByTaskId(OtherTaskId));
        Assert.Equal(2, store.GetAll().Count);
    }

    [Fact]
    public void Add_ManyRedeliveries_OnlyOneStored()
    {
        // simulates a broker redelivering the same message a few times
        var store = new EventStore();
        var eventId = Guid.NewGuid();

        for (int i = 0; i < 10; i++)
        {
            store.Add(MakeEvent(eventId, TaskId, "E" + i));
        }

        Assert.Single(store.GetAll());
    }

    [Fact]
    public void EvictedEvent_ItsIdIsForgotten_AllowsReAdd()
    {
        // The dedup window equals the bounded store capacity. Once an event is
        // evicted, its id is dropped from the "seen" set: a redelivery after that
        // point is accepted again (documented, acceptable for a capped cache).
        var store = new EventStore();
        var oldestId = Guid.NewGuid();

        store.Add(MakeEvent(oldestId, TaskId, "will-be-evicted"));

        // push the first event out of the 1000-entry window
        for (int i = 0; i < 1000; i++)
        {
            store.Add(MakeEvent(Guid.NewGuid(), TaskId, "filler" + i));
        }

        Assert.DoesNotContain(store.GetAll(), e => e.EventId == oldestId);

        Assert.True(store.Add(MakeEvent(oldestId, TaskId, "accepted-again")));
    }

    [Fact]
    public void Add_Duplicate_DoesNotEvictAnything()
    {
        // a rejected duplicate must not consume capacity: with the cap already
        // reached, adding a duplicate must leave the set of stored events unchanged.
        var store = new EventStore();
        var duplicateId = Guid.NewGuid();
        store.Add(MakeEvent(duplicateId, TaskId, "seed"));

        for (int i = 0; i < 999; i++)
        {
            store.Add(MakeEvent(Guid.NewGuid(), TaskId, "filler" + i));
        }

        var before = store.GetAll().Select(e => e.EventId).ToList();

        Assert.False(store.Add(MakeEvent(duplicateId, TaskId, "duplicate")));

        var after = store.GetAll().Select(e => e.EventId).ToList();
        Assert.Equal(before, after);
    }
}
