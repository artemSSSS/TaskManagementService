using TaskEventsListener;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Тесты in-memory EventStore слушателя: ограничение размера,
/// порядок событий, потокобезопасность.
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

        // добавляем 1500 событий при лимите 1000
        for (int i = 0; i < 1500; i++)
        {
            store.Add(MakeEvent("Event" + i));
        }

        var result = store.GetAll();

        // хранилище не должно расти бесконечно
        Assert.Equal(1000, result.Count);

        // самые старые (0..499) вытеснены
        Assert.DoesNotContain(result, x => x.Title == "Event0");
        Assert.DoesNotContain(result, x => x.Title == "Event499");

        // самые новые (1000..1499) на месте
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

        // 4*500 = 2000 событий при лимите 1000 — хранилище должно
        // выжить без исключений и не превысить лимит
        Assert.True(store.GetAll().Count <= 1000);
    }

    private static TaskChangedEvent MakeEvent(string title) =>
        new(Guid.NewGuid(), "Updated", title, UserTaskStatus.New, DateTime.UtcNow.AddTicks(0));

    private static string TitleOf(TaskChangedEvent evt) => evt.Title;
}