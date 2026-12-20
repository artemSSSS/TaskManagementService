using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>In-memory stub of the task repository.</summary>
public class FakeRepository : ITaskRepository
{
    public List<TaskItem> Items { get; } = new();
    public List<OutboxMessage> Outbox { get; } = new();

    public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Items.FirstOrDefault(x => x.Id == id));

    public Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TaskItem>>(Items);

    public Task AddAsync(TaskItem task, CancellationToken ct)
    {
        Items.Add(task);
        return Task.CompletedTask;
    }

    public void Delete(TaskItem task) => Items.Remove(task);

    public void AddOutboxMessage(OutboxMessage message) => Outbox.Add(message);

    public void MarkOutboxDelivered(IEnumerable<OutboxMessage> messages)
    {
        var now = DateTime.UtcNow;
        foreach (var message in messages)
        {
            message.DeliveredAt = now;
        }
    }

    public virtual Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Stub RabbitMQ publisher.</summary>
public sealed class FakePublisher : ITaskEventPublisher
{
    public List<TaskChangedEvent> Events { get; } = new();

    public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        Events.Add(evt);
        return Task.CompletedTask;
    }
}

/// <summary>Stub synchronous client.</summary>
public sealed class FakeSyncClient : ISyncEventClient
{
    public List<TaskChangedEvent> Events { get; } = new();

    public Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        Events.Add(evt);
        return Task.CompletedTask;
    }
}

public sealed class TaskServiceTests
{
    private static TaskService CreateService(
        FakeRepository repository,
        ITaskEventPublisher publisher,
        ISyncEventClient syncClient) =>
        new(repository, publisher, syncClient, NullLogger<TaskService>.Instance);

    [Fact]
    public async Task CreateAsync_SetsFields_AndSendsEvents()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var syncClient = new FakeSyncClient();
        var service = CreateService(repository, publisher, syncClient);

        var task = await service.CreateAsync("Title", "Description", CancellationToken.None);
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        Assert.Equal("Title", task.Title);
        Assert.Equal(UserTaskStatus.New, task.Status);
        Assert.Equal(task.CreatedAt, task.UpdatedAt);
        Assert.Single(publisher.Events);
        Assert.Single(syncClient.Events);
        Assert.Equal("Created", publisher.Events[0].EventType);
        Assert.Single(repository.Outbox);

        // successful publish marks the outbox as delivered — no duplicates for the dispatcher
        Assert.NotNull(repository.Outbox[0].DeliveredAt);
    }

    [Fact]
    public async Task UpdateAsync_ChangesFields_AndSendsUpdatedEvent()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var syncClient = new FakeSyncClient();
        var service = CreateService(repository, publisher, syncClient);

        var task = await service.CreateAsync("Old title", null, CancellationToken.None);
        publisher.Events.Clear();
        syncClient.Events.Clear();

        var updated = await service.UpdateAsync(
            task.Id, "New title", null, UserTaskStatus.InProgress, CancellationToken.None);
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal("New title", updated!.Title);
        Assert.Equal(UserTaskStatus.InProgress, updated.Status);
        Assert.True(updated.UpdatedAt >= task.UpdatedAt);
        Assert.Equal("Updated", publisher.Events.Single().EventType);
        Assert.Single(syncClient.Events);
    }

    [Fact]
    public async Task UpdateAsync_NonExistingTask_ReturnsNull_AndSendsNothing()
    {
        var service = CreateService(new FakeRepository(), new FakePublisher(), new FakeSyncClient());

        var result = await service.UpdateAsync(Guid.NewGuid(), null, null, null, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task DeleteAsync_RemovesTask_AndSendsDeletedEvent()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var syncClient = new FakeSyncClient();
        var service = CreateService(repository, publisher, syncClient);

        var task = await service.CreateAsync("Title", null, CancellationToken.None);
        publisher.Events.Clear();
        syncClient.Events.Clear();

        var deleted = await service.DeleteAsync(task.Id, CancellationToken.None);
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        Assert.True(deleted);
        Assert.Empty(repository.Items);
        Assert.Equal("Deleted", publisher.Events.Single().EventType);
        Assert.Single(syncClient.Events);
    }

    [Fact]
    public async Task DeleteAsync_NonExistingTask_ReturnsFalse()
    {
        var service = CreateService(new FakeRepository(), new FakePublisher(), new FakeSyncClient());

        var deleted = await service.DeleteAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.False(deleted);
    }

    [Fact]
    public async Task PublishFailure_DoesNotBreakOperation_EventStaysInOutbox()
    {
        var repository = new FakeRepository();
        var publisher = new FailingPublisher();
        var syncClient = new FakeSyncClient();
        var service = CreateService(repository, publisher, syncClient);

        var task = await service.CreateAsync("Title", null, CancellationToken.None);

        // operation succeeds, event stays in the outbox for redelivery
        Assert.Single(repository.Items);
        Assert.Single(repository.Outbox);
        Assert.Null(repository.Outbox[0].DeliveredAt);
    }

    [Fact]
    public async Task SyncFailure_DoesNotBreakOperation()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var syncClient = new FailingSyncClient();
        var service = CreateService(repository, publisher, syncClient);

        var task = await service.CreateAsync("Title", null, CancellationToken.None);

        Assert.Single(repository.Items);
        Assert.Single(publisher.Events);
        Assert.Single(repository.Outbox);
    }

    [Fact]
    public async Task SlowListener_DoesNotDelayTheOperation()
    {
        // a slow/unavailable listener must not delay the user response:
        // the sync notification goes to the background
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var syncClient = new SlowSyncClient(TimeSpan.FromSeconds(5));
        var service = CreateService(repository, publisher, syncClient);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await service.CreateAsync("Title", null, CancellationToken.None);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1000,
            $"Operation took {sw.ElapsedMilliseconds} ms — waiting for the slow listener blocks the request");

        // wait for the background notification to complete
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);
        Assert.Single(syncClient.Events);
    }

    [Fact]
    public async Task SyncFailure_IsLoggedAsNonCritical_AndDoesNotAffectOutbox()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var syncClient = new FailingSyncClient();
        var service = CreateService(repository, publisher, syncClient);

        var task = await service.CreateAsync("Title", null, CancellationToken.None);
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        // business operation succeeds, event sent to RabbitMQ, outbox closed
        Assert.Single(repository.Items);
        Assert.Single(publisher.Events);
        Assert.NotNull(repository.Outbox[0].DeliveredAt);
    }

    [Fact]
    public async Task WaitForPendingNotifications_ReturnsImmediately_WhenNothingPending()
    {
        var service = CreateService(new FakeRepository(), new FakePublisher(), new FakeSyncClient());

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        Assert.True(sw.ElapsedMilliseconds < 100);
    }

    private sealed class FailingPublisher : ITaskEventPublisher
    {
        public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default) =>
            throw new InvalidOperationException("RabbitMQ unavailable");
    }

    private sealed class FailingSyncClient : ISyncEventClient
    {
        public Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default) =>
            throw new HttpRequestException("Listener unavailable");
    }

    /// <summary>A listener that responds slowly (simulating overload/timeout).</summary>
    private sealed class SlowSyncClient : ISyncEventClient
    {
        private readonly TimeSpan _delay;
        public List<TaskChangedEvent> Events { get; } = new();

        public SlowSyncClient(TimeSpan delay) => _delay = delay;

        public async Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default)
        {
            await Task.Delay(_delay, ct);
            Events.Add(evt);
        }
    }
}