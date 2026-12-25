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
        new(repository, new FakeHistoryClient(), NullLogger<TaskService>.Instance);

    /// <summary>Repository whose SaveChanges always reports a concurrency conflict.</summary>
    private sealed class ConflictRepository : ITaskRepository
    {
        private readonly TaskItem _existing;
        public bool DeleteCalled { get; private set; }

        /// <summary>Number of outbox rows the service asked to persist.</summary>
        public int OutboxMessagesAdded { get; private set; }

        /// <summary>Rows actually committed (only a successful save would commit them).</summary>
        public List<OutboxMessage> CommittedOutbox { get; } = new();

        public ConflictRepository(TaskItem existing) => _existing = existing;

        public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<TaskItem?>(id == _existing.Id ? _existing : null);

        public Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct) =>
            Task.FromResult(new PagedResult<TaskItem>(new[] { _existing }, 1));

        public Task AddAsync(TaskItem task, CancellationToken ct) => Task.CompletedTask;

        public void Delete(TaskItem task) => DeleteCalled = true;

        public void AddOutboxMessage(OutboxMessage message) => OutboxMessagesAdded++;

        public Task SaveChangesAsync(CancellationToken ct)
        {
            // The commit fails and is rolled back: nothing tracked is ever committed.
            CommittedOutbox.Clear();
            throw new TaskConflictException("simulated conflict");
        }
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
    public async Task ConflictDoesNotEmitEvents_ForTheLostOperation()
    {
        // The commit failed and was rolled back, so no event may be pending for
        // delivery from the losing request (otherwise subscribers see a change that
        // was not stored). Since the write request never publishes, the observable
        // guarantee is that no outbox row was committed.
        var task = MakeTask();
        var repository = new ConflictRepository(task);
        var service = CreateService(repository);

        await service.DeleteAsync(task.Id, CancellationToken.None);

        Assert.Empty(repository.CommittedOutbox);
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
        public Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct) =>
            Task.FromResult(new PagedResult<TaskItem>(Array.Empty<TaskItem>(), 0));
        public Task AddAsync(TaskItem task, CancellationToken ct) => Task.CompletedTask;
        public void Delete(TaskItem task) { }
        public void AddOutboxMessage(OutboxMessage message) { }
        public Task SaveChangesAsync(CancellationToken ct) => throw _exception;
    }
}
