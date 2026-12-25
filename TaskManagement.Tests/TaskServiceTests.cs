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

    public virtual Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Deserializes the outbox payloads: what TaskService "promises" to publish.
    /// The write request only records these pending rows; the dispatcher publishes them.
    /// </summary>
    public IReadOnlyList<TaskChangedEvent> OutboxEvents() =>
        Outbox.Select(m => System.Text.Json.JsonSerializer.Deserialize<TaskChangedEvent>(m.Payload)!)
              .ToList();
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
        ITaskEventQueryClient historyClient) =>
        new(repository, historyClient, NullLogger<TaskService>.Instance);

    [Fact]
    public async Task CreateAsync_SetsFields_AndWritesPendingOutboxEvent()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakeHistoryClient());

        var task = await service.CreateAsync("Title", "Description", CancellationToken.None);

        Assert.Equal("Title", task.Title);
        Assert.Equal(UserTaskStatus.New, task.Status);
        Assert.Equal(task.CreatedAt, task.UpdatedAt);

        // exactly one channel: a single pending outbox row. The request never publishes;
        // the dispatcher will pick it up and mark it delivered after publishing.
        var message = Assert.Single(repository.Outbox);
        Assert.Null(message.DeliveredAt);
        Assert.Equal("Created", repository.OutboxEvents().Single().EventType);
    }

    [Fact]
    public async Task UpdateAsync_ChangesFields_AndWritesUpdatedOutboxEvent()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakeHistoryClient());

        var task = await service.CreateAsync("Old title", null, CancellationToken.None);

        var updated = await service.UpdateAsync(
            task.Id, "New title", null, UserTaskStatus.InProgress, CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal("New title", updated!.Title);
        Assert.Equal(UserTaskStatus.InProgress, updated.Status);
        Assert.True(updated.UpdatedAt >= task.UpdatedAt);

        // create + update = two pending outbox rows, the last one being the update
        Assert.Equal(2, repository.Outbox.Count);
        Assert.All(repository.Outbox, m => Assert.Null(m.DeliveredAt));
        Assert.Equal("Updated", repository.OutboxEvents().Last().EventType);
    }

    [Fact]
    public async Task UpdateAsync_NonExistingTask_ReturnsNull_AndWritesNothing()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakeHistoryClient());

        var result = await service.UpdateAsync(Guid.NewGuid(), null, null, null, CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(repository.Outbox);
    }

    [Fact]
    public async Task DeleteAsync_RemovesTask_AndWritesDeletedOutboxEvent()
    {
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakeHistoryClient());

        var task = await service.CreateAsync("Title", null, CancellationToken.None);

        var deleted = await service.DeleteAsync(task.Id, CancellationToken.None);

        Assert.True(deleted);
        Assert.Empty(repository.Items);
        Assert.Equal("Deleted", repository.OutboxEvents().Last().EventType);
    }

    [Fact]
    public async Task DeleteAsync_NonExistingTask_ReturnsFalse()
    {
        var service = CreateService(new FakeRepository(), new FakeHistoryClient());

        var deleted = await service.DeleteAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.False(deleted);
    }

    [Fact]
    public async Task WriteRequest_NeverMarksTheEventDelivered_BrokerIsNotTouched()
    {
        // The core property of the outbox pattern: the request only records the intent.
        // Whether RabbitMQ is up or down is irrelevant here - the row stays pending and
        // delivery is the dispatcher's job.
        var repository = new FakeRepository();
        var service = CreateService(repository, new FakeHistoryClient());

        await service.CreateAsync("T", null, CancellationToken.None);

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

        var service = CreateService(new FakeRepository(), historyClient);

        var history = await service.GetHistoryAsync(taskId, CancellationToken.None);

        Assert.Single(history);
        Assert.Equal(taskId, history[0].TaskId);
    }
}
