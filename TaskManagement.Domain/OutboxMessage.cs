namespace TaskManagement.Domain;

/// <summary>
/// Сообщение в outbox-таблице: событие, которое должно быть гарантированно
/// доставлено подписчикам. Заполняется в одной транзакции с изменением задачи.
/// </summary>
public sealed class OutboxMessage
{
    /// <summary>Уникальный идентификатор сообщения.</summary>
    public Guid Id { get; set; }

    /// <summary>JSON-сериализованное тело события.</summary>
    public string Payload { get; set; } = string.Empty;

    /// <summary>Тип события (Created / Updated / Deleted).</summary>
    public string EventType { get; set; } = string.Empty;

    /// <summary>Дата и время постановки в очередь (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Дата и время успешной доставки (UTC), null — ещё не доставлено.</summary>
    public DateTime? DeliveredAt { get; set; }
}