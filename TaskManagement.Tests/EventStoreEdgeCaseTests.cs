using TaskEventsListener;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Additional boundary tests for the listener EventStore:
/// exact limit boundaries, concurrency stress, GetAll isolation.
/// </summary>
public sealed class EventStoreEdgeCaseTests
{
    private static TaskChangedEvent MakeEvent(string title) =>
        new(Guid.NewGuid(), "Updated", title, UserTaskStatus.New, DateTime.UtcNow);

    [Fact]
    public void Add_ExactlyUpToLimit_NoEviction()
    {
        var store = new EventStore();

        // the limit is 1000: exactly 1000 events must all be kept
        for (int i = 0; i < 1000; i++)
        {
            store.Add(MakeEvent("E" + i));
        }

        var result = store.GetAll();
        Assert.Equal(1000, result.Count);
        Assert.Contains(result, x => x.Title == "E0");
        Assert.Contains(result, x => x.Title == "E999");
    }

    [Fact]
    public void Add_OneOverLimit_EvictsExactlyOneOldest()
    {
        var store = new EventStore();

        for (int i = 0; i < 1001; i++)
        {
            store.Add(MakeEvent("E" + i));
        }

        var result = store.GetAll();
        Assert.Equal(1000, result.Count);
        Assert.DoesNotContain(result, x => x.Title == "E0");   // oldest evicted
        Assert.Contains(result, x => x.Title == "E1");          // the rest kept
        Assert.Contains(result, x => x.Title == "E1000");       // newest kept
    }

    [Fact]
    public void GetAll_ReturnsSnapshot_LaterAddsDoNotMutateReturnedCollection()
    {
        var store = new EventStore();
        store.Add(MakeEvent("first"));

        var snapshot = store.GetAll();
        store.Add(MakeEvent("second"));

        // the snapshot is a copy: the earlier view is not modified by later writes
        Assert.Single(snapshot);
        Assert.Equal(2, store.GetAll().Count);
    }

    [Fact]
    public void Add_NullTitle_DoesNotThrow_StoreKeepsWorking()
    {
        var store = new EventStore();

        var evtWithNullTitle = new TaskChangedEvent(Guid.NewGuid(), "Created", null!, UserTaskStatus.New, DateTime.UtcNow);
        store.Add(evtWithNullTitle);
        store.Add(MakeEvent("after"));

        var result = store.GetAll();
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task ConcurrentAddAndGetAll_NoExceptions()
    {
        // NOTE: eviction in EventStore is inherently racy under concurrent writers:
        // Count can momentarily exceed the limit before the eviction loop runs.
        // The strict guarantees asserted here: no exceptions and no unbounded growth.
        var store = new EventStore();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

                // The load is applied in chunks that yield to the scheduler (see ThreadPoolWork):
        // an uninterrupted spin loop holds its pool thread for the whole 2 s and starves
        // the async tests running in parallel with it, until the thread pool grows slowly
        // enough that their own timing assertions fail on a small CI runner.
        var writer = Task.Run(async () =>
        {
            try
            {
                int i = 0;
                await ThreadPoolWork.LoopUntilCancelledAsync(cts.Token,
                    () => store.Add(MakeEvent("W" + i++)));
            }
            catch (Exception ex) { failures.Enqueue(ex); }
        });

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            try
            {
                await ThreadPoolWork.LoopUntilCancelledAsync(cts.Token, () =>
                {
                    // exercise the read path only: it must never throw
                    _ = store.GetAll().Count;
                });
            }
            catch (Exception ex) { failures.Enqueue(ex); }
        })).ToArray();

        await Task.WhenAll(new[] { writer }.Concat(readers).ToArray());

        Assert.Empty(failures);
        // bounded memory: once writers stopped the store settles at the limit
        Assert.True(store.GetAll().Count <= 1000);
    }

    [Fact]
    public void Events_PreservedWithExactFieldValues()
    {
        var store = new EventStore();
        var id = Guid.NewGuid();
        var occurred = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var evt = new TaskChangedEvent(id, "Deleted", "Important title", UserTaskStatus.Done, occurred);

        store.Add(evt);

        var stored = store.GetAll().Single();
        Assert.Equal(id, stored.TaskId);
        Assert.Equal("Deleted", stored.EventType);
        Assert.Equal("Important title", stored.Title);
        Assert.Equal(UserTaskStatus.Done, stored.Status);
        Assert.Equal(occurred, stored.OccurredAt);
    }
}