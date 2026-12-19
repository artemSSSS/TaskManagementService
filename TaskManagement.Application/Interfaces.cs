using TaskManagement.Domain;

namespace TaskManagement.Application;

public interface ITaskRepository
{
    Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct);
    Task AddAsync(TaskItem task, CancellationToken ct);
    void Delete(TaskItem task);
    Task SaveChangesAsync(CancellationToken ct);
}

public interface ITaskEventPublisher
{
    Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default);
}

public interface ISyncEventClient
{
    Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default);
}

public interface ITaskService
{
    Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct);
    Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct);
    Task<TaskItem> CreateAsync(string title, string? description, CancellationToken ct);
    Task<TaskItem?> UpdateAsync(Guid id, string? title, string? description, UserTaskStatus? status, CancellationToken ct);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct);
}
