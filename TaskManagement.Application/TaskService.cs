using System.Text.Json;
using Microsoft.Extensions.Logging;
using TaskManagement.Domain;

namespace TaskManagement.Application;

/// <summary>
/// Task management business logic.
/// Task changes and their events are recorded in the database atomically (outbox),
/// and the events are delivered to subscribers asynchronously via the message queue,
/// so a slow or unavailable subscriber never blocks the user's request.
/// Reading a task's event history is a synchronous call: the caller needs the
/// answer immediately and is told when the listener is unavailable.
/// </summary>
public sealed class TaskService : ITaskService
{
    private readonly ITaskRepository _repository;
    private readonly ITaskEventPublisher _publisher;
    private readonly ITaskEventQueryClient _historyClient;
    private readonly ILogger<TaskService> _logger;

    public TaskService(
        ITaskRepository repository,
        ITaskEventPublisher publisher,
        ITaskEventQueryClient historyClient,
        ILogger<TaskService> logger)
    {
        _repository = repository;
        _publisher = publisher;
        _historyClient = historyClient;
        _logger = logger;
    }

    public async Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct)
    {
        // Defensive clamping: a client must not be able to request an unbounded
        // read (a full-table scan + full materialization does not scale).
        if (offset < 0) offset = 0;
        if (limit <= 0) limit = ITaskService.DefaultPageSize;
        if (limit > ITaskService.MaxPageSize) limit = ITaskService.MaxPageSize;

        return await _repository.GetPageAsync(offset, limit, ct);
    }

    public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
        _repository.GetByIdAsync(id, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(Guid id, CancellationToken ct) =>
        _historyClient.GetHistoryAsync(id, ct);

    public async Task<TaskItem> CreateAsync(string title, string? description, CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        var task = new TaskItem
        {
            Id = Guid.NewGuid(),
            Title = title,
            Description = description,
            Status = UserTaskStatus.New,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _repository.AddAsync(task, ct);
        await CommitWithEventAsync(task, "Created", ct);
        return task;
    }

    public async Task<TaskItem?> UpdateAsync(
        Guid id,
        string? title,
        string? description,
        UserTaskStatus? status,
        CancellationToken ct)
    {
        var task = await _repository.GetByIdAsync(id, ct);
        if (task is null) return null;

        if (title is not null) task.Title = title;
        if (description is not null) task.Description = description;
        if (status is not null) task.Status = status.Value;

        task.UpdatedAt = DateTime.UtcNow;

        try
        {
            await CommitWithEventAsync(task, "Updated", ct);
        }
        catch (TaskConflictException ex)
        {
            // A concurrent request deleted the task while this update was in flight:
            // nothing was persisted, so from the caller's point of view it no longer exists.
            _logger.LogInformation(ex,
                "Update of task {TaskId} conflicted with a concurrent change; reporting not found", id);
            return null;
        }

        return task;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        var task = await _repository.GetByIdAsync(id, ct);
        if (task is null) return false;

        _repository.Delete(task);

        try
        {
            await CommitWithEventAsync(task, "Deleted", ct);
        }
        catch (TaskConflictException ex)
        {
            // Another request deleted the task first. Nothing was persisted (no event
            // was emitted for this lost race), and the task is gone: report "not found"
            // instead of surfacing an error to the client.
            _logger.LogInformation(ex,
                "Delete of task {TaskId} lost a race with a concurrent delete; reporting not found", id);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Saves the task change and the outbox event in a single transaction, then makes a
    /// single best-effort attempt to publish the event immediately.
    /// Undelivered events are re-sent by <see cref="OutboxDispatcher"/>, so the event is
    /// delivered exactly once (at-least-once) and only through the asynchronous channel.
    /// </summary>
    private async Task CommitWithEventAsync(TaskItem task, string eventType, CancellationToken ct)
    {
        var evt = new TaskChangedEvent(
            task.Id,
            eventType,
            task.Title,
            task.Status,
            DateTime.UtcNow);

        var outboxMessage = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            Payload = JsonSerializer.Serialize(evt),
            CreatedAt = DateTime.UtcNow
        };

        _repository.AddOutboxMessage(outboxMessage);

        // Mark the outbox message as delivered and save everything in one
        // transaction first: the dispatcher will only see the message if the
        // fast publish fails.
        outboxMessage.DeliveredAt = DateTime.UtcNow;
        await _repository.SaveChangesAsync(ct);

        try
        {
            await _publisher.PublishAsync(evt, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "RabbitMQ publish failed for task {TaskId}; event will be retried via outbox", task.Id);

            // Return the message to the queue for redelivery by the dispatcher
            outboxMessage.DeliveredAt = null;
            await _repository.SaveChangesAsync(ct);
        }
    }
}
