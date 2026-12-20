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
        ITaskEventPublisher publisher,
        ISyncEventClient syncClient) =>
        new(repository, publisher, syncClient, NullLogger<TaskService>.Instance);

    [Fact]
    public async Task ParallelCreate_EveryOperationProducesExactlyOneOutboxMessage()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakePublisher(), new FakeSyncClient());

        const int parallelism = 32;
        await Task.WhenAll(Enumerable.Range(0, parallelism)
            .Select(_ => service.CreateAsync("bulk", null, CancellationToken.None)));
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        Assert.Equal(parallelism, repository.Items.Count);
        // no lost outbox messages under contention
        Assert.Equal(parallelism, repository.Outbox.Count);
        Assert.All(repository.Outbox, m => Assert.NotNull(m.DeliveredAt));
    }

    [Fact]
    public async Task ParallelUpdate_SameTask_LastWriteWins_NoCorruption()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakePublisher(), new FakeSyncClient());
        var task = await service.CreateAsync("shared", null, CancellationToken.None);

        // concurrent updates of the same task with different titles
        await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => service.UpdateAsync(
                task.Id, $"title-{i}", null, UserTaskStatus.InProgress, CancellationToken.None)));
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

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
        var service = CreateService(repository, new FakePublisher(), new FakeSyncClient());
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
        var service = CreateService(repository, new FakePublisher(), new FakeSyncClient());

        const int chains = 20;
        var tasks = Enumerable.Range(0, chains).Select(_ => Task.Run(async () =>
        {
            var t = await service.CreateAsync("mixed", null, CancellationToken.None);
            await service.UpdateAsync(t.Id, "upd", null, UserTaskStatus.Done, CancellationToken.None);
            await service.DeleteAsync(t.Id, CancellationToken.None);
        })).ToArray();
        await Task.WhenAll(tasks);
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        // every chain deleted its own task: no leftovers
        Assert.Empty(repository.ItemsSnapshot);
        // each chain writes exactly 3 outbox messages (create + update + delete)
        Assert.Equal(chains * 3, repository.OutboxSnapshot.Count);
    }

    [Fact]
    public async Task PendingNotificationCounter_ReturnsToZero_AfterBurst()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakePublisher(), new FastSyncClient());

        await Task.WhenAll(Enumerable.Range(0, 100)
            .Select(_ => service.CreateAsync("burst", null, CancellationToken.None)));

        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        // no pending notifications remain (no counter leak)
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds < 100);
    }

    [Fact]
    public async Task PublisherDeadlockFree_UnderHighConcurrency()
    {
        // a publisher with an artificial delay: concurrent publishes must all complete
        var repository = new FakeRepository();
        var publisher = new DelayedPublisher(TimeSpan.FromMilliseconds(10));
        var service = CreateService(repository, publisher, new FakeSyncClient());

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => service.CreateAsync("d", null, CancellationToken.None)));
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);
        sw.Stop();

        Assert.Equal(50, publisher.Events.Count);
        // generous margin, but catches full serialization deadlocks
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

        public Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct)
        {
            lock (_lock)
            {
                return Task.FromResult<IReadOnlyList<TaskItem>>(_items.ToList());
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

        public void MarkOutboxDelivered(IEnumerable<OutboxMessage> messages) { }

        public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Sync client that completes immediately (fast path).</summary>
    private sealed class FastSyncClient : ISyncEventClient
    {
        public Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    /// <summary>Publisher with a small delay per publish (simulates broker latency).</summary>
    private sealed class DelayedPublisher : ITaskEventPublisher
    {
        private readonly TimeSpan _delay;
        public List<TaskChangedEvent> Events { get; } = new();
        private readonly object _lock = new();

        public DelayedPublisher(TimeSpan delay) => _delay = delay;

        public async Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
        {
            await Task.Delay(_delay, ct);
            lock (_lock) { Events.Add(evt); }
        }
    }
}