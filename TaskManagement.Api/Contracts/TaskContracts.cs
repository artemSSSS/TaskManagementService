using System.ComponentModel.DataAnnotations;
using TaskManagement.Domain;

namespace TaskManagement.Api.Contracts;

/// <summary>Запрос на создание задачи.</summary>
public sealed record CreateTaskRequest(
    [Required(ErrorMessage = "Title is required")]
    [StringLength(200, MinimumLength = 1, ErrorMessage = "Title must be between 1 and 200 characters")]
    string Title,

    [StringLength(2000, ErrorMessage = "Description must not exceed 2000 characters")]
    string? Description);

/// <summary>Запрос на частичное обновление задачи.</summary>
public sealed record UpdateTaskRequest(
    [StringLength(200, MinimumLength = 1, ErrorMessage = "Title must be between 1 and 200 characters")]
    string? Title,

    [StringLength(2000, ErrorMessage = "Description must not exceed 2000 characters")]
    string? Description,

    UserTaskStatus? Status);

/// <summary>Ответ с данными задачи.</summary>
public sealed record TaskResponse(
    Guid Id,
    string Title,
    string? Description,
    UserTaskStatus Status,
    DateTime CreatedAt,
    DateTime UpdatedAt)
{
    /// <summary>Преобразует доменную сущность в DTO ответа.</summary>
    public static TaskResponse From(TaskItem task) =>
        new(task.Id, task.Title, task.Description, task.Status, task.CreatedAt, task.UpdatedAt);
}
