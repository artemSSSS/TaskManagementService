using TaskManagement.Domain;

namespace TaskManagement.Application;

/// <summary>Репозиторий задач.</summary>
public interface ITaskRepository
{
    /// <summary>Находит задачу по идентификатору или null.</summary>
    Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct);

    /// <summary>Возвращает все задачи.</summary>
    Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct);

    /// <summary>Добавляет новую задачу.</summary>
    Task AddAsync(TaskItem task, CancellationToken ct);

    /// <summary>Помечает задачу на удаление.</summary>
    void Delete(TaskItem task);

        /// <summary>Добавляет событие в outbox в рамках текущей транзакции.</summary>
    void AddOutboxMessage(OutboxMessage message);

    /// <summary>Помечает specified outbox-сообщения доставленными.</summary>
    void MarkOutboxDelivered(IEnumerable<OutboxMessage> messages);

    /// <summary>Сохраняет изменения в БД.</summary>
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>
/// Репозиторий outbox-сообщений для фонового диспетчера.
/// Выдача сообщений атомарно блокирует их от параллельной выдачи
/// (SKIP LOCKED), поэтому диспетчер не дублирует быструю публикацию TaskService.
/// </summary>
public interface IOutboxRepository
{
        /// <summary>
    /// Атомарно забирает партию недоставленных сообщений в обработку
    /// (SKIP LOCKED) и сохраняет Changes.
    /// </summary>
    Task<IReadOnlyList<OutboxMessage>> DequeueUndeliveredAsync(int batch, CancellationToken ct);

    /// <summary>Возвращает сообщения в очередь на повторную доставку (DeliveredAt = null).</summary>
    Task MarkUndeliveredAsync(IEnumerable<Guid> ids, CancellationToken ct);
}

/// <summary>Публикатор событий изменений задач в очередь сообщений.</summary>
public interface ITaskEventPublisher
{
    /// <summary>Публикует событие. Бросает исключение при недоставке брокеру.</summary>
    Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default);
}

/// <summary>Синхронный HTTP-клиент для уведомления сервиса-слушателя.</summary>
public interface ISyncEventClient
{
    /// <summary>Отправляет событие слушателю. Бросает исключение при сбое.</summary>
    Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default);
}

/// <summary>Бизнес-логика управления задачами.</summary>
public interface ITaskService
{
    /// <summary>Возвращает все задачи.</summary>
    Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct);

    /// <summary>Возвращает задачу по идентификатору или null.</summary>
    Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct);

    /// <summary>Создаёт задачу со статусом New.</summary>
    Task<TaskItem> CreateAsync(string title, string? description, CancellationToken ct);

    /// <summary>Частично обновляет задачу; null — поле не меняется.</summary>
    Task<TaskItem?> UpdateAsync(Guid id, string? title, string? description, UserTaskStatus? status, CancellationToken ct);

        /// <summary>Удаляет задачу; false — задача не найдена.</summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Ожидает завершения фоновых best-effort sync-уведомлений.
    /// Используется при graceful shutdown, чтобы не обрывать отправку на середине.
    /// </summary>
    Task WaitForPendingNotificationsAsync(CancellationToken ct);
}
