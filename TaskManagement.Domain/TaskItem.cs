namespace TaskManagement.Domain;

/// <summary>Task lifecycle statuses.</summary>
public enum UserTaskStatus
{
    /// <summary>A new task.</summary>
    New = 0,
    /// <summary>A task in progress.</summary>
    InProgress = 1,
    /// <summary>A completed task.</summary>
    Done = 2
}

/// <summary>A user task.</summary>
public sealed class TaskItem
{
    /// <summary>Unique task identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>Task title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Task description.</summary>
    public string? Description { get; set; }

    /// <summary>Current task status.</summary>
    public UserTaskStatus Status { get; set; } = UserTaskStatus.New;

    /// <summary>Creation timestamp (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Last update timestamp (UTC).</summary>
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Task change event published to subscribers.</summary>
public sealed record TaskChangedEvent(
    Guid TaskId,
    string EventType,
    string Title,
    UserTaskStatus Status,
    DateTime OccurredAt)
{
    /// <summary>
    /// Unique id of this event instance — the idempotency key. Delivery is
    /// at-least-once, so the same event can arrive again after a reconnect or a
    /// retried publish; consumers deduplicate by this id. It is generated once per
    /// event and carried through the outbox payload, so a redelivery keeps the same
    /// value (unlike <see cref="TaskId"/>, which repeats across a task's events).
    /// </summary>
    public Guid EventId { get; init; } = Guid.NewGuid();
}
