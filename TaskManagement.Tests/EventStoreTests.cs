using TaskEventsListener;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Tests for the listener's in-memory EventStore: size limit,
/// event order, thread safety.
/// </summary>
public sealed class EventStoreTests
{
    [Fact]
    public void Add_SingleEvent_GetAll_ReturnsIt()
    {
        var store = new EventStore();

        store.Add(MakeEvent("single"));

        var result = store.GetAll();
        Assert.Single(result);
        Assert.Equal("single", TitleOf(result.First()));
    }

    [Fact]
    public void Add_MultipleEvents_GetAll_PreservesChronologicalOrder()
    {
        var store = new EventStore();

        store.Add(MakeEvent("first"));
        store.Add(MakeEvent("second"));
        store.Add(MakeEvent("third"));

        var result = store.GetAll().ToList();

        Assert.Equal(3, result.Count);
        Assert.Equal("first", TitleOf(result[0]));
        Assert.Equal("second", TitleOf(result[1]));
        Assert.Equal("third", TitleOf(result[2]));
    }

    [Fact]
    public void Add_ExceedsLimit_OldestEventsAreEvicted()
    {
        var store = new EventStore();

        // add 1500 events with a limit of 1000
        for (int i = 0; i < 1500; i++)
        {
            store.Add(MakeEvent("Event" + i));
        }

        var result = store.GetAll();

        // the store must not grow without bound
        Assert.Equal(1000, result.Count);

        // the oldest ones (0..499) are evicted
        Assert.DoesNotContain(result, x => x.Title == "Event0");
        Assert.DoesNotContain(result, x => x.Title == "Event499");

        // the newest ones (1000..1499) are in place
        Assert.Contains(result, x => x.Title == "Event1000");
        Assert.Contains(result, x => x.Title == "Event1499");
    }

    [Fact]
    public async Task Add_FromMultipleThreads_NoExceptionsAndCorrectCount()
    {
        var store = new EventStore();
        int threads = 4;
        int perThread = 500;

        var tasks = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < perThread; i++)
            {
                store.Add(MakeEvent("T" + t + "-" + i));
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // 4*500 = 2000 events with a limit of 1000 — the store must
        // survive without exceptions and not exceed the limit
        Assert.True(store.GetAll().Count <= 1000);
    }

    private static TaskChangedEvent MakeEvent(string title) =>
        new(Guid.NewGuid(), "Updated", title, UserTaskStatus.New, DateTime.UtcNow.AddTicks(0));

    private static string TitleOf(TaskChangedEvent evt) => evt.Title;
}