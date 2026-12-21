using System.ComponentModel.DataAnnotations;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Api.Contracts;

/// <summary>Request to create a task.</summary>
public sealed record CreateTaskRequest(
    [Required(ErrorMessage = "Title is required")]
    [StringLength(200, MinimumLength = 1, ErrorMessage = "Title must be between 1 and 200 characters")]
    string Title,

    [StringLength(2000, ErrorMessage = "Description must not exceed 2000 characters")]
    string? Description);

/// <summary>Request for a partial task update.</summary>
public sealed record UpdateTaskRequest(
    [StringLength(200, MinimumLength = 1, ErrorMessage = "Title must be between 1 and 200 characters")]
    string? Title,

    [StringLength(2000, ErrorMessage = "Description must not exceed 2000 characters")]
    string? Description,

    UserTaskStatus? Status);

/// <summary>Task data response.</summary>
public sealed record TaskResponse(
    Guid Id,
    string Title,
    string? Description,
    UserTaskStatus Status,
    DateTime CreatedAt,
    DateTime UpdatedAt)
{
    /// <summary>Maps the domain entity to the response DTO.</summary>
    public static TaskResponse From(TaskItem task) =>
        new(task.Id, task.Title, task.Description, task.Status, task.CreatedAt, task.UpdatedAt);
}

/// <summary>
/// One page of tasks plus pagination metadata, so clients never have to fetch
/// the whole collection at once.
/// </summary>
public sealed record PagedTasksResponse(
    IReadOnlyList<TaskResponse> Items,
    int Total,
    int Offset,
    int Limit)
{
    /// <summary>Builds the response, echoing back the effective offset/limit.</summary>
    public static PagedTasksResponse From(PagedResult<TaskItem> page, int offset, int limit) =>
        new(page.Items.Select(TaskResponse.From).ToList(), page.Total, offset, limit);
}

/// <summary>Task change event as exposed by the history endpoint.</summary>
public sealed record TaskEventResponse(
    Guid TaskId,
    string EventType,
    string Title,
    UserTaskStatus Status,
    DateTime OccurredAt)
{
    /// <summary>Maps the domain event to the response DTO.</summary>
    public static TaskEventResponse From(TaskChangedEvent evt) =>
        new(evt.TaskId, evt.EventType, evt.Title, evt.Status, evt.OccurredAt);
}