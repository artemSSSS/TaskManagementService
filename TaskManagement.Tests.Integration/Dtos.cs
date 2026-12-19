namespace TaskManagement.IntegrationTests;

/// <summary>DTO for a task as returned by the API.</summary>
internal sealed record TaskDto(
    Guid Id,
    string Title,
    string? Description,
    int Status,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>DTO for an event as returned by the listener.</summary>
internal sealed record EventDto(
    Guid TaskId,
    string EventType,
    string Title,
    int Status,
    DateTime OccurredAt);