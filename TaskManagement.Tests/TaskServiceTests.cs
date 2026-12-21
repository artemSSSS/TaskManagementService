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

    public Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct)
    {
        var ordered = Items.OrderBy(x => x.CreatedAt).ToList();
        return Task.FromResult(new PagedResult<TaskItem>(
            ordered.Skip(offset).Take(limit).ToList(), ordered.Count));
    }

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

/// <summary>Stub synchronous history client (reads the listener's event history).</summary>
public sealed class FakeHistoryClient : ITaskEventQueryClient
{
    public List<TaskChangedEvent> Events { get; } = new();

    public Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(
        Guid taskId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TaskChangedEvent>>(
            Events.Where(e => e.TaskId == taskId).ToList());
}

public sealed class TaskServiceTests
{
    private static TaskService CreateService(
        FakeRepository repository,
        ITaskEventPublisher publisher,
        ITaskEventQueryClient historyClient) =>
        new(repository, publisher, historyClient, NullLogger<TaskService>.Instance);

    [Fact]
    public async Task CreateAsync_SetsFields_AndPublishesEvent()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var historyClient = new FakeHistoryClient();
        var service = CreateService(repository, publisher, historyClient);

        var task = await service.CreateAsync("Title", "Description", CancellationToken.None);

        Assert.Equal("Title", task.Title);
        Assert.Equal(UserTaskStatus.New, task.Status);
        Assert.Equal(task.CreatedAt, task.UpdatedAt);

        // exactly one channel: the asynchronous publish. No duplicate sync write.
        Assert.Single(publisher.Events);
        Assert.Equal("Created", publisher.Events[0].EventType);
        Assert.Single(repository.Outbox);

        // successful publish marks the outbox as delivered — no duplicates for the dispatcher
        Assert.NotNull(repository.Outbox[0].DeliveredAt);
    }

    [Fact]
    public async Task UpdateAsync_ChangesFields_AndPublishesUpdatedEvent()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var historyClient = new FakeHistoryClient();
        var service = CreateService(repository, publisher, historyClient);

        var task = await service.CreateAsync("Old title", null, CancellationToken.None);
        publisher.Events.Clear();

        var updated = await service.UpdateAsync(
            task.Id, "New title", null, UserTaskStatus.InProgress, CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal("New title", updated!.Title);
        Assert.Equal(UserTaskStatus.InProgress, updated.Status);
        Assert.True(updated.UpdatedAt >= task.UpdatedAt);
        Assert.Equal("Updated", publisher.Events.Single().EventType);
    }

    [Fact]
    public async Task UpdateAsync_NonExistingTask_ReturnsNull_AndPublishesNothing()
    {
        var publisher = new FakePublisher();
        var service = CreateService(new FakeRepository(), publisher, new FakeHistoryClient());

        var result = await service.UpdateAsync(Guid.NewGuid(), null, null, null, CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(publisher.Events);
    }

    [Fact]
    public async Task DeleteAsync_RemovesTask_AndPublishesDeletedEvent()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var historyClient = new FakeHistoryClient();
        var service = CreateService(repository, publisher, historyClient);

        var task = await service.CreateAsync("Title", null, CancellationToken.None);
        publisher.Events.Clear();

        var deleted = await service.DeleteAsync(task.Id, CancellationToken.None);

        Assert.True(deleted);
        Assert.Empty(repository.Items);
        Assert.Equal("Deleted", publisher.Events.Single().EventType);
    }

    [Fact]
    public async Task DeleteAsync_NonExistingTask_ReturnsFalse()
    {
        var service = CreateService(new FakeRepository(), new FakePublisher(), new FakeHistoryClient());

        var deleted = await service.DeleteAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.False(deleted);
    }

    [Fact]
    public async Task PublishFailure_DoesNotBreakOperation_EventStaysInOutbox()
    {
        var repository = new FakeRepository();
        var publisher = new FailingPublisher();
        var service = CreateService(repository, publisher, new FakeHistoryClient());

        var task = await service.CreateAsync("Title", null, CancellationToken.None);

        // operation succeeds, event stays in the outbox for redelivery
        Assert.Single(repository.Items);
        Assert.Single(repository.Outbox);
        Assert.Null(repository.Outbox[0].DeliveredAt);
    }

    [Fact]
    public async Task GetHistoryAsync_DelegatesToTheListenerClient()
    {
        var historyClient = new FakeHistoryClient();
        var taskId = Guid.NewGuid();
        historyClient.Events.Add(new TaskChangedEvent(
            taskId, "Created", "T", UserTaskStatus.New, DateTime.UtcNow));

        var service = CreateService(new FakeRepository(), new FakePublisher(), historyClient);

        var history = await service.GetHistoryAsync(taskId, CancellationToken.None);

        Assert.Single(history);
        Assert.Equal(taskId, history[0].TaskId);
    }

    private sealed class FailingPublisher : ITaskEventPublisher
    {
        public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default) =>
            throw new InvalidOperationException("RabbitMQ unavailable");
    }
}
