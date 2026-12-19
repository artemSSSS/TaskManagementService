namespace TaskManagement.Domain;

/// <summary>
/// A message in the outbox table: an event that must be guaranteed
/// delivery to subscribers. Written in the same transaction as the task change.
/// </summary>
public sealed class OutboxMessage
{
    /// <summary>Unique message identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>JSON-serialized event payload.</summary>
    public string Payload { get; set; } = string.Empty;

    /// <summary>Event type (Created / Updated / Deleted).</summary>
    public string EventType { get; set; } = string.Empty;

    /// <summary>Enqueue timestamp (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Successful delivery timestamp (UTC); null — not delivered yet.</summary>
    public DateTime? DeliveredAt { get; set; }
}