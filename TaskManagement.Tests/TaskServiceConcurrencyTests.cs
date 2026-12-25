using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Concurrency behavior of <see cref="TaskService"/>: parallel operations
/// must not lose events, corrupt state or deadlock.
/// </summary>
public sealed class TaskServiceConcurrencyTests
{
    private static TaskService CreateService(
        ITaskRepository repository,
        ITaskEventQueryClient historyClient) =>
        new(repository, historyClient, NullLogger<TaskService>.Instance);

    [Fact]
    public async Task ParallelCreate_EveryOperationProducesExactlyOneOutboxMessage()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakeHistoryClient());

        const int parallelism = 32;
        await Task.WhenAll(Enumerable.Range(0, parallelism)
            .Select(_ => service.CreateAsync("bulk", null, CancellationToken.None)));

        Assert.Equal(parallelism, repository.Items.Count);
        // no lost outbox messages under contention
        Assert.Equal(parallelism, repository.Outbox.Count);
        // and every one of them is pending (the dispatcher will publish them)
        Assert.All(repository.Outbox, m => Assert.Null(m.DeliveredAt));
    }

    [Fact]
    public async Task ParallelUpdate_SameTask_LastWriteWins_NoCorruption()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakeHistoryClient());
        var task = await service.CreateAsync("shared", null, CancellationToken.None);

        // concurrent updates of the same task with different titles
        await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => service.UpdateAsync(
                task.Id, $"title-{i}", null, UserTaskStatus.InProgress, CancellationToken.None)));

        var stored = await service.GetByIdAsync(task.Id, CancellationToken.None);
        Assert.NotNull(stored);
        // the final title is one of the written values, not a torn/merged string
        Assert.Matches(@"^title-\d+$", stored!.Title);
        Assert.Equal(UserTaskStatus.InProgress, stored.Status);
    }

    [Fact]
    public async Task ParallelDelete_SameTask_ExactlyOneSuccessRestReturnFalse()
    {
        // SynchronizedRepository models a real database under concurrency:
        // exactly one caller can win the delete race.
        var repository = new SynchronizedRepository();
        var service = CreateService(repository, new FakeHistoryClient());
        var task = await service.CreateAsync("t", null, CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.DeleteAsync(task.Id, CancellationToken.None)));

        Assert.Empty(repository.ItemsSnapshot);
        Assert.Single(results.Where(r => r));
        Assert.Equal(4, results.Count(r => !r));
    }

    [Fact]
    public async Task MixedOperations_DoNotLoseOutboxMessages()
    {
        // the synchronized repository behaves like a single-connection database,
        // so parallel create->update->delete chains must produce exact event accounting
        var repository = new SynchronizedRepository();
        var service = CreateService(repository, new FakeHistoryClient());

        const int chains = 20;
        var tasks = Enumerable.Range(0, chains).Select(_ => Task.Run(async () =>
        {
            var t = await service.CreateAsync("mixed", null, CancellationToken.None);
            await service.UpdateAsync(t.Id, "upd", null, UserTaskStatus.Done, CancellationToken.None);
            await service.DeleteAsync(t.Id, CancellationToken.None);
        })).ToArray();
        await Task.WhenAll(tasks);

        // every chain deleted its own task: no leftovers
        Assert.Empty(repository.ItemsSnapshot);
        // each chain writes exactly 3 outbox messages (create + update + delete)
        Assert.Equal(chains * 3, repository.OutboxSnapshot.Count);
    }

    [Fact]
    public async Task ParallelWrites_DoNotSerialiseBehindTheBroker()
    {
        // With the dispatcher as the only publisher, a request never touches RabbitMQ,
        // so a slow broker cannot make writes queue up: parallel creates must stay fast.
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakeHistoryClient());

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => service.CreateAsync("d", null, CancellationToken.None)));
        sw.Stop();

        Assert.Equal(50, repository.Outbox.Count);
        // no broker in the write path: the only cost is the in-memory write
        Assert.True(sw.ElapsedMilliseconds < 5000);
    }

    /// <summary>
    /// Thread-safe in-memory repository: List&lt;T&gt; is not thread-safe, while
    /// a real DB serializes conflicting operations. Used to test concurrent races.
    /// </summary>
    private sealed class SynchronizedRepository : ITaskRepository
    {
        private readonly object _lock = new();
        private readonly List<TaskItem> _items = new();
        private readonly List<OutboxMessage> _outbox = new();

        public IReadOnlyList<TaskItem> ItemsSnapshot { get { lock (_lock) return _items.ToList(); } }
        public IReadOnlyList<OutboxMessage> OutboxSnapshot { get { lock (_lock) return _outbox.ToList(); } }

        public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct)
        {
            lock (_lock)
            {
                return Task.FromResult<TaskItem?>(_items.FirstOrDefault(x => x.Id == id));
            }
        }

        public Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct)
        {
            lock (_lock)
            {
                var ordered = _items.OrderBy(x => x.CreatedAt).ToList();
                return Task.FromResult(new PagedResult<TaskItem>(
                    ordered.Skip(offset).Take(limit).ToList(), ordered.Count));
            }
        }

        public Task AddAsync(TaskItem task, CancellationToken ct)
        {
            lock (_lock) { _items.Add(task); }
            return Task.CompletedTask;
        }

        public void Delete(TaskItem task)
        {
            lock (_lock) { _items.Remove(task); }
        }

        public void AddOutboxMessage(OutboxMessage message)
        {
            lock (_lock) { _outbox.Add(message); }
        }

        public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
