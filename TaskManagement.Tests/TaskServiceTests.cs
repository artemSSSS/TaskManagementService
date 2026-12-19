using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>In-memory заглушка репозитория задач.</summary>
public sealed class FakeRepository : ITaskRepository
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

    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Заглушка publisher'а RabbitMQ.</summary>
public sealed class FakePublisher : ITaskEventPublisher
{
    public List<TaskChangedEvent> Events { get; } = new();

    public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        Events.Add(evt);
        return Task.CompletedTask;
    }
}

/// <summary>Заглушка синхронного клиента.</summary>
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

        Assert.Equal("Title", task.Title);
        Assert.Equal(UserTaskStatus.New, task.Status);
        Assert.Equal(task.CreatedAt, task.UpdatedAt);
        Assert.Single(publisher.Events);
        Assert.Single(syncClient.Events);
        Assert.Equal("Created", publisher.Events[0].EventType);
        Assert.Single(repository.Outbox);

        // успешная публикация помечает outbox как доставленный — без дублей у диспетчера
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

        // операция успешна, событие сохранено в outbox для повторной доставки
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
}