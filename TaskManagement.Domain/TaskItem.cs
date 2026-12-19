namespace TaskManagement.Domain;

/// <summary>Статусы жизненного цикла задачи.</summary>
public enum UserTaskStatus
{
    /// <summary>Новая задача.</summary>
    New = 0,
    /// <summary>Задача в работе.</summary>
    InProgress = 1,
    /// <summary>Задача выполнена.</summary>
    Done = 2
}

/// <summary>Задача пользователя.</summary>
public sealed class TaskItem
{
    /// <summary>Уникальный идентификатор задачи.</summary>
    public Guid Id { get; set; }

    /// <summary>Название задачи.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Описание задачи.</summary>
    public string? Description { get; set; }

    /// <summary>Текущий статус задачи.</summary>
    public UserTaskStatus Status { get; set; } = UserTaskStatus.New;

    /// <summary>Дата и время создания (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Дата и время последнего изменения (UTC).</summary>
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Событие изменения задачи для публикации подписчикам.</summary>
public sealed record TaskChangedEvent(
    Guid TaskId,
    string EventType,
    string Title,
    UserTaskStatus Status,
    DateTime OccurredAt);
