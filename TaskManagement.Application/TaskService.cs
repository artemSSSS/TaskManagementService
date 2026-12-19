using Microsoft.Extensions.Logging;
using TaskManagement.Domain;

namespace TaskManagement.Application;

public sealed class TaskService : ITaskService
{
    private readonly ITaskRepository _repository;
    private readonly ITaskEventPublisher _publisher;
    private readonly ISyncEventClient _syncClient;
    private readonly ILogger<TaskService> _logger;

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
        await _repository.SaveChangesAsync(ct);

        await PublishAndNotifyAsync(task, "Created", ct);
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

        await _repository.SaveChangesAsync(ct);
        await PublishAndNotifyAsync(task, "Updated", ct);

        return task;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        var task = await _repository.GetByIdAsync(id, ct);
        if (task is null) return false;

        _repository.Delete(task);
        await _repository.SaveChangesAsync(ct);
        await PublishAndNotifyAsync(task, "Deleted", ct);

        return true;
    }

    private async Task PublishAndNotifyAsync(TaskItem task, string eventType, CancellationToken ct)
    {
        var evt = new TaskChangedEvent(
            task.Id,
            eventType,
            task.Title,
            task.Status,
            DateTime.UtcNow);

        try
        {
            await _publisher.PublishAsync(evt, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RabbitMQ publish failed for task {TaskId}", task.Id);
        }

        try
        {
            await _syncClient.NotifyAsync(evt, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sync listener call failed for task {TaskId}", task.Id);
        }
    }
}
