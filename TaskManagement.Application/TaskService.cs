using System.Text.Json;
using Microsoft.Extensions.Logging;
using TaskManagement.Domain;

namespace TaskManagement.Application;

/// <summary>
/// Task management business logic.
/// Task changes and their events are recorded in the database atomically (outbox),
/// while best-effort notifications (RabbitMQ, synchronous listener) run
/// after the commit and do not affect the success of the operation.
/// </summary>
public sealed class TaskService : ITaskService
{
    private readonly ITaskRepository _repository;
    private readonly ITaskEventPublisher _publisher;
    private readonly ISyncEventClient _syncClient;
    private readonly ILogger<TaskService> _logger;

    /// <summary>Number of background sync notifications not yet completed.</summary>
    private int _pendingNotifications;

    /// <summary>Waits for all background sync notifications to complete (for graceful shutdown).</summary>
    public async Task WaitForPendingNotificationsAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _pendingNotifications) > 0 && !ct.IsCancellationRequested)
        {
            await Task.Delay(50, ct);
        }
    }

    public TaskService(
        ITaskRepository repository,
        ITaskEventPublisher publisher,
        ISyncEventClient syncClient,
        ILogger<TaskService> logger)
    {
        _repository = repository;
        _publisher = publisher;
        _syncClient = syncClient;
        _logger = logger;
    }

    public Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct) =>
        _repository.GetAllAsync(ct);

    public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
        _repository.GetByIdAsync(id, ct);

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
    /// Saves the task change and the outbox event in a single transaction,
    /// then performs best-effort event delivery to subscribers.
    /// Undelivered events are re-sent by <see cref="OutboxDispatcher"/>.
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

        // The sync notification is a best-effort channel on top of the guaranteed
        // RabbitMQ delivery. We don't wait for it: otherwise an unavailable
        // listener would delay the user's HTTP response through all retries
        // (up to the HttpClient timeout).
        Interlocked.Increment(ref _pendingNotifications);
        _ = NotifyListenerInBackgroundAsync(evt, task.Id);
    }

    /// <summary>
    /// Sends the event to the listener outside the user request.
    /// Errors are logged and affect nothing: delivery is guaranteed
    /// via RabbitMQ and the outbox.
    /// </summary>
    private async Task NotifyListenerInBackgroundAsync(TaskChangedEvent evt, Guid taskId)
    {
        try
        {
            await _syncClient.NotifyAsync(evt, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Sync listener notification failed for task {TaskId}; " +
                "delivery is guaranteed via RabbitMQ, so this is non-critical", taskId);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingNotifications);
        }
    }
}