using System.Text.Json;
using Microsoft.Extensions.Logging;
using TaskManagement.Domain;

namespace TaskManagement.Application;

/// <summary>
/// Бизнес-логика управления задачами.
/// Изменения задач и события об них фиксируются в БД атомарно (outbox),
/// а Best-effort-уведомления (RabbitMQ, синхронный слушатель) выполняются
/// после коммита и не влияют на успешность операции.
/// </summary>
public sealed class TaskService : ITaskService
{
    private readonly ITaskRepository _repository;
    private readonly ITaskEventPublisher _publisher;
    private readonly ISyncEventClient _syncClient;
    private readonly ILogger<TaskService> _logger;

        /// <summary>Число фоновых sync-уведомлений, ещё не завершённых.</summary>
    private int _pendingNotifications;

    /// <summary>Ожидает завершения всех фоновых sync-уведомлений (для graceful shutdown).</summary>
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

        await CommitWithEventAsync(task, "Updated", ct);
        return task;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        var task = await _repository.GetByIdAsync(id, ct);
        if (task is null) return false;

        _repository.Delete(task);
        await CommitWithEventAsync(task, "Deleted", ct);
        return true;
    }

    /// <summary>
    /// Сохраняет изменения задачи и событие в outbox одной транзакцией,
    /// затем выполняет best-effort доставку событий подписчикам.
    /// Недоставленные события повторно отправляет <see cref="OutboxDispatcher"/>.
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

                // Сначала помечаем outbox как доставленный и сохраняем всё одной транзакцией:
        // диспетчер увидит сообщение только при сбое быстрой публикации.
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

            // Возвращаем сообщение в очередь на повторную доставку диспетчером
            outboxMessage.DeliveredAt = null;
            await _repository.SaveChangesAsync(ct);
        }

                // Синхронное уведомление — best-effort канал поверх гарантированной доставки
                // через RabbitMQ. Не ждём его завершения: иначе недоступный слушатель
                // задержит HTTP-ответ пользователя на время всех retry (до таймаута HttpClient).
                Interlocked.Increment(ref _pendingNotifications);
                _ = NotifyListenerInBackgroundAsync(evt, task.Id);
    }

    /// <summary>
    /// Отправляет событие слушателю вне запроса пользователя.
    /// Ошибка логируется и не влияет ни на что: гарантия доставки
    /// обеспечивается RabbitMQ и outbox.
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
