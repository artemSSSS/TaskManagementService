namespace TaskManagement.Domain;

public enum UserTaskStatus
{
    New = 0,
    InProgress = 1,
    Done = 2
}

public sealed class TaskItem
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public UserTaskStatus Status { get; set; } = UserTaskStatus.New;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed record TaskChangedEvent(
    Guid TaskId,
    string EventType,
    string Title,
    UserTaskStatus Status,
    DateTime OccurredAt);
