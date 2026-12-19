using TaskManagement.Domain;

namespace TaskManagement.Api.Contracts;

public sealed record CreateTaskRequest(string Title, string? Description);

public sealed record UpdateTaskRequest(
    string? Title,
    string? Description,
    UserTaskStatus? Status);

public sealed record TaskResponse(
    Guid Id,
    string Title,
    string? Description,
    UserTaskStatus Status,
    DateTime CreatedAt,
    DateTime UpdatedAt)
{
    public static TaskResponse From(TaskItem task) =>
        new(task.Id, task.Title, task.Description, task.Status, task.CreatedAt, task.UpdatedAt);
}
