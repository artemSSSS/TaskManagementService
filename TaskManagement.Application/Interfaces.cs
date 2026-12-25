using TaskManagement.Domain;

namespace TaskManagement.Application;

/// <summary>
/// A single page of results plus the total number of items, so a client can
/// paginate without loading the whole table (unbounded reads do not scale).
/// </summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total);

/// <summary>Task repository.</summary>
public interface ITaskRepository
{
    /// <summary>Finds a task by identifier, or null.</summary>
    Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Returns one page of tasks ordered by creation time, plus the total count.
    /// </summary>
    Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct);

    /// <summary>Adds a new task.</summary>
    Task AddAsync(TaskItem task, CancellationToken ct);

    /// <summary>Marks a task for deletion.</summary>
    void Delete(TaskItem task);

    /// <summary>
    /// Adds an event to the outbox within the current transaction, in the
    /// <b>pending</b> state (<see cref="OutboxMessage.DeliveredAt"/> is null).
    /// It is the dispatcher - never the write request - that publishes it and
    /// marks it delivered, which is what makes the outbox the single source of truth.
    /// </summary>
    void AddOutboxMessage(OutboxMessage message);

    /// <summary>Saves changes to the database.</summary>
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>
/// Outbox repository for the background dispatcher.
/// The dispatcher is the only publisher: it claims a batch of pending rows under
/// <c>FOR UPDATE SKIP LOCKED</c> (holding the row locks for the whole
/// publish-and-mark step) and marks each message delivered only <b>after</b> the
/// publish succeeded. Because the claim and the mark share one transaction, several
/// dispatchers running in parallel never process the same message.
/// </summary>
public interface IOutboxRepository
{
    /// <summary>
    /// Claims up to <paramref name="batch"/> pending messages (oldest first,
    /// atomically, <c>FOR UPDATE SKIP LOCKED</c>), invokes <paramref name="dispatch"/>
    /// for each, and marks a message delivered only when the callback returns true.
    /// A callback that returns false (or throws) leaves the message pending, so the
    /// next cycle retries it; the successful ones in the same batch are still committed.
    /// </summary>
    /// <returns>The number of messages actually delivered in this cycle.</returns>
    Task<int> DispatchPendingAsync(
        int batch,
        Func<OutboxMessage, Task<bool>> dispatch,
        CancellationToken ct);
}

/// <summary>Publisher of task change events to the message queue.</summary>
public interface ITaskEventPublisher
{
    /// <summary>Publishes an event. Throws when delivery to the broker fails.</summary>
    Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default);
}

/// <summary>
/// Synchronous HTTP client for the read edge of the listener service:
/// fetches the event history of a task and waits for the response,
/// because the caller needs the data immediately to render the task history.
/// </summary>
public interface ITaskEventQueryClient
{
    /// <summary>
    /// Returns the events recorded for the given task.
    /// Throws when the listener is unreachable or answers with an error.
    /// </summary>
    Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(Guid taskId, CancellationToken ct = default);
}

/// <summary>Task management business logic.</summary>
public interface ITaskService
{
    /// <summary>Page size used when the caller does not specify a limit.</summary>
    const int DefaultPageSize = 50;

    /// <summary>Upper bound for the page size; larger values are clamped.</summary>
    const int MaxPageSize = 200;

    /// <summary>
    /// Returns one page of tasks ordered by creation time, plus the total count.
    /// The limit is clamped to <see cref="MaxPageSize"/> so a client cannot request
    /// an unbounded read.
    /// </summary>
    Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct);

    /// <summary>Returns a task by identifier, or null.</summary>
    Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct);

    /// <summary>Creates a task with status New.</summary>
    Task<TaskItem> CreateAsync(string title, string? description, CancellationToken ct);

    /// <summary>Partially updates a task; null means the field is not changed.</summary>
    Task<TaskItem?> UpdateAsync(Guid id, string? title, string? description, UserTaskStatus? status, CancellationToken ct);

    /// <summary>Deletes a task; false means the task was not found.</summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Returns the task event history from the listener service (synchronous call).
    /// Throws when the listener is unavailable, so the API can answer 503.
    /// </summary>
    Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(Guid id, CancellationToken ct);
}