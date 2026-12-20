using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;
using Xunit;

namespace TaskManagement.Tests;

/// <summary>
/// A lost concurrency race in the persistence layer must be translated into a
/// normal business outcome ("not found"), never into an unhandled error:
/// otherwise a concurrent delete/update surfaces to the client as HTTP 500.
/// </summary>
public sealed class TaskServiceConflictTests
{
    private static TaskService CreateService(ITaskRepository repository) =>
        new(repository, new FakePublisher(), new FakeSyncClient(), NullLogger<TaskService>.Instance);

    /// <summary>Repository whose SaveChanges always reports a concurrency conflict.</summary>
    private sealed class ConflictRepository : ITaskRepository
    {
        private readonly TaskItem _existing;
        public bool DeleteCalled { get; private set; }
        public int OutboxMessagesAdded { get; private set; }

        public ConflictRepository(TaskItem existing) => _existing = existing;

        public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<TaskItem?>(id == _existing.Id ? _existing : null);

        public Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TaskItem>>(new[] { _existing });

        public Task AddAsync(TaskItem task, CancellationToken ct) => Task.CompletedTask;

        public void Delete(TaskItem task) => DeleteCalled = true;

        public void AddOutboxMessage(OutboxMessage message) => OutboxMessagesAdded++;

        public void MarkOutboxDelivered(IEnumerable<OutboxMessage> messages) { }

        public Task SaveChangesAsync(CancellationToken ct) =>
            throw new TaskConflictException("simulated conflict");
    }

    private static TaskItem MakeTask() => new()
    {
        Id = Guid.NewGuid(),
        Title = "existing",
        Status = UserTaskStatus.New,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    [Fact]
    public async Task Delete_LosingRace_ReturnsFalse_InsteadOfThrowing()
    {
        var task = MakeTask();
        var repository = new ConflictRepository(task);
        var service = CreateService(repository);

        var deleted = await service.DeleteAsync(task.Id, CancellationToken.None);

        // false means "not found": the API maps it to 404, not 500
        Assert.False(deleted);
    }

    [Fact]
    public async Task Update_LosingRace_ReturnsNull_InsteadOfThrowing()
    {
        var task = MakeTask();
        var repository = new ConflictRepository(task);
        var service = CreateService(repository);

        var updated = await service.UpdateAsync(
            task.Id, "new title", null, UserTaskStatus.Done, CancellationToken.None);

        // null means "not found": the API maps it to 404, not 500
        Assert.Null(updated);
    }

    [Fact]
    public async Task ConflictDuringDelete_DoesNotReportSuccess()
    {
        // regression guard: the lost race must not be mistaken for a completed delete,
        // otherwise two callers would both get 204 for the same task
        var task = MakeTask();
        var service = CreateService(new ConflictRepository(task));

        Assert.False(await service.DeleteAsync(task.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ConflictDoesNotPublishEvents_ForTheLostOperation()
    {
        // The commit failed and was rolled back, so no event may reach subscribers
        // from the losing request (otherwise subscribers see a change that was not stored).
        var task = MakeTask();
        var repository = new ConflictRepository(task);
        var publisher = new FakePublisher();
        var service = new TaskService(
            repository, publisher, new FakeSyncClient(), NullLogger<TaskService>.Instance);

        await service.DeleteAsync(task.Id, CancellationToken.None);
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        Assert.Empty(publisher.Events);
    }

    [Fact]
    public async Task Create_StillPropagatesUnexpectedPersistenceErrors()
    {
        // Only conflicts are translated: a genuine infrastructure failure must not be
        // silently swallowed into "not found".
        var repository = new ThrowingRepository(new TimeoutException("db down"));
        var service = CreateService(repository);

        await Assert.ThrowsAsync<TimeoutException>(
            () => service.CreateAsync("t", null, CancellationToken.None));
    }

    /// <summary>Repository throwing an arbitrary exception from SaveChanges.</summary>
    private sealed class ThrowingRepository : ITaskRepository
    {
        private readonly Exception _exception;
        public ThrowingRepository(Exception exception) => _exception = exception;

        public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) => Task.FromResult<TaskItem?>(null);
        public Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TaskItem>>(Array.Empty<TaskItem>());
        public Task AddAsync(TaskItem task, CancellationToken ct) => Task.CompletedTask;
        public void Delete(TaskItem task) { }
        public void AddOutboxMessage(OutboxMessage message) { }
        public void MarkOutboxDelivered(IEnumerable<OutboxMessage> messages) { }
        public Task SaveChangesAsync(CancellationToken ct) => throw _exception;
    }
}
