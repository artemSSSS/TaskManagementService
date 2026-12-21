using Microsoft.AspNetCore.Mvc;
using TaskManagement.Api.Contracts;
using TaskManagement.Application;

namespace TaskManagement.Api.Controllers;

/// <summary>REST API for managing tasks.</summary>
[ApiController]
[Route("api/tasks")]
[Produces("application/json")]
public sealed class TasksController : ControllerBase
{
    private readonly ITaskService _taskService;

    public TasksController(ITaskService taskService) => _taskService = taskService;

    /// <summary>
    /// Returns one page of tasks ordered by creation time.
    /// The total count is returned so clients can paginate.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedTasksResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedTasksResponse>> GetPage(
        CancellationToken ct,
        [FromQuery] int offset = 0,
        [FromQuery] int limit = ITaskService.DefaultPageSize)
    {
        // Normalise at the boundary so an unbounded or nonsensical request can never
        // reach the data layer: the service receives safe values and the response
        // echoes exactly what was applied.
        var effectiveOffset = offset < 0 ? 0 : offset;
        var effectiveLimit = limit <= 0 ? ITaskService.DefaultPageSize
            : limit > ITaskService.MaxPageSize ? ITaskService.MaxPageSize : limit;

        var page = await _taskService.GetPageAsync(effectiveOffset, effectiveLimit, ct);

        return Ok(PagedTasksResponse.From(page, effectiveOffset, effectiveLimit));
    }

    /// <summary>Returns a task by identifier.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(TaskResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TaskResponse>> GetById(Guid id, CancellationToken ct)
    {
        var task = await _taskService.GetByIdAsync(id, ct);
        return task is null ? NotFound() : Ok(TaskResponse.From(task));
    }

    /// <summary>Creates a new task.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(TaskResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TaskResponse>> Create(
        CreateTaskRequest request,
        CancellationToken ct)
    {
        var task = await _taskService.CreateAsync(request.Title, request.Description, ct);
        return CreatedAtAction(nameof(GetById), new { id = task.Id }, TaskResponse.From(task));
    }

    /// <summary>Partially updates a task (null fields are left unchanged).</summary>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(TaskResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TaskResponse>> Update(
        Guid id,
        UpdateTaskRequest request,
        CancellationToken ct)
    {
        var task = await _taskService.UpdateAsync(
            id, request.Title, request.Description, request.Status, ct);

        return task is null ? NotFound() : Ok(TaskResponse.From(task));
    }

    /// <summary>Deletes a task.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var deleted = await _taskService.DeleteAsync(id, ct);
        return deleted ? NoContent() : NotFound();
    }

    /// <summary>
    /// Returns the event history of a task as recorded by the listener service.
    /// This is a synchronous cross-service call: the client waits for the listener's
    /// answer. When the listener is unavailable the API reports 503 — the data cannot
    /// be produced locally, and an empty list would be misleading.
    /// </summary>
    [HttpGet("{id:guid}/events")]
    [ProducesResponseType(typeof(IEnumerable<TaskEventResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IEnumerable<TaskEventResponse>>> GetHistory(
        Guid id,
        CancellationToken ct)
    {
        // Distinguish "task does not exist" (404) from "task exists but has no
        // events yet" (200 with an empty list): otherwise a client cannot tell a
        // typo in the id from a task that simply has no history.
        var task = await _taskService.GetByIdAsync(id, ct);
        if (task is null) return NotFound();

        try
        {
            var events = await _taskService.GetHistoryAsync(id, ct);
            return Ok(events.Select(TaskEventResponse.From));
        }
        catch (ListenerUnavailableException)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                "The event listener service is unavailable");
        }
    }
}