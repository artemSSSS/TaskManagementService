using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;
using Xunit;

public sealed class FakeRepository : ITaskRepository
{
    public List<TaskItem> Items { get; } = new();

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

    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class FakePublisher : ITaskEventPublisher
{
    public List<TaskChangedEvent> Events { get; } = new();

    public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        Events.Add(evt);
        return Task.CompletedTask;
    }
}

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
    [Fact]
    public async Task CreateAsync_SetsFields_AndSendsEvents()
    {
        var repository = new FakeRepository();
        var publisher = new FakePublisher();
        var syncClient = new FakeSyncClient();

        var service = new TaskService(
            repository,
            publisher,
            syncClient,
            NullLogger<TaskService>.Instance);

        var task = await service.CreateAsync("Title", "Description", CancellationToken.None);

        Assert.Equal("Title", task.Title);
        Assert.Equal(UserTaskStatus.New, task.Status);
        Assert.Equal(task.CreatedAt, task.UpdatedAt);
        Assert.Single(publisher.Events);
        Assert.Single(syncClient.Events);
        Assert.Equal("Created", publisher.Events[0].EventType);
    }
}
