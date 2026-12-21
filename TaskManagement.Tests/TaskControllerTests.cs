using Microsoft.AspNetCore.Mvc;
using TaskManagement.Api.Contracts;
using TaskManagement.Api.Controllers;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Unit tests for <see cref="TasksController"/>: status codes and mapping
/// with a stubbed service (no HTTP stack involved).
/// </summary>
public sealed class TasksControllerTests
{
    /// <summary>Recording stub of the task service.</summary>
    private sealed class StubTaskService : ITaskService
    {
        public TaskItem? TaskToReturn { get; set; }
        public IReadOnlyList<TaskItem> Tasks { get; set; } = Array.Empty<TaskItem>();
        public bool DeleteResult { get; set; }
        public Exception? ThrowOnUpdate { get; set; }
        public IReadOnlyList<TaskChangedEvent> History { get; set; } = Array.Empty<TaskChangedEvent>();
        public Exception? ThrowOnHistory { get; set; }

        /// <summary>The offset/limit the controller actually asked for (clamped values).</summary>
        public int? RequestedOffset { get; private set; }
        public int? RequestedLimit { get; private set; }

        public Task<TaskItem> CreateAsync(string title, string? description, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TaskItem?> UpdateAsync(
            Guid id, string? title, string? description, UserTaskStatus? status, CancellationToken ct)
        {
            if (ThrowOnUpdate is not null) throw ThrowOnUpdate;
            return Task.FromResult<TaskItem?>(TaskToReturn);
        }

        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(DeleteResult);

        public Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct)
        {
            RequestedOffset = offset;
            RequestedLimit = limit;
            var ordered = Tasks.OrderBy(x => x.CreatedAt).ToList();
            return Task.FromResult(new PagedResult<TaskItem>(
                ordered.Skip(offset).Take(limit).ToList(), ordered.Count));
        }

        public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(TaskToReturn);

        public Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(Guid id, CancellationToken ct)
        {
            if (ThrowOnHistory is not null) throw ThrowOnHistory;
            return Task.FromResult(History);
        }
    }

    private static TasksController CreateController(StubTaskService service) =>
        new(service);

    // ---------- GetPage ----------

    [Fact]
    public async Task GetPage_Returns200_WithMappedTasks_AndMetadata()
    {
        var task = MakeTask("T1");
        var controller = CreateController(new StubTaskService { Tasks = new[] { task } });

        var result = await controller.GetPage(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var page = Assert.IsType<PagedTasksResponse>(ok.Value);
        Assert.Single(page.Items);
        Assert.Equal("T1", page.Items.Single().Title);
        Assert.Equal(1, page.Total);
        Assert.Equal(0, page.Offset);
        Assert.Equal(ITaskService.DefaultPageSize, page.Limit);
    }

    [Fact]
    public async Task GetPage_Empty_Returns200_WithEmptyList()
    {
        var controller = CreateController(new StubTaskService());

        var result = await controller.GetPage(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var page = Assert.IsType<PagedTasksResponse>(ok.Value);
        Assert.Empty(page.Items);
        Assert.Equal(0, page.Total);
    }

    [Fact]
    public async Task GetPage_ClampsLimit_ToMax()
    {
        // a client cannot request an unbounded read: the limit is clamped
        var service = new StubTaskService();
        var controller = CreateController(service);

        var result = await controller.GetPage(CancellationToken.None, offset: 0, limit: 100_000);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var page = Assert.IsType<PagedTasksResponse>(ok.Value);
        Assert.Equal(ITaskService.MaxPageSize, page.Limit);
        Assert.Equal(ITaskService.MaxPageSize, service.RequestedLimit);
    }

    [Fact]
    public async Task GetPage_NegativeOffset_IsClampedToZero()
    {
        var service = new StubTaskService();
        var controller = CreateController(service);

        var result = await controller.GetPage(CancellationToken.None, offset: -5, limit: 10);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var page = Assert.IsType<PagedTasksResponse>(ok.Value);
        Assert.Equal(0, page.Offset);
        Assert.Equal(0, service.RequestedOffset);
    }

    // ---------- GetById ----------

    [Fact]
    public async Task GetById_Found_Returns200_WithCorrectBody()
    {
        var task = MakeTask("Find me", UserTaskStatus.Done);
        var controller = CreateController(new StubTaskService { TaskToReturn = task });

        var result = await controller.GetById(task.Id, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<TaskResponse>(ok.Value);
        Assert.Equal(task.Id, body.Id);
        Assert.Equal(UserTaskStatus.Done, body.Status);
    }

    [Fact]
    public async Task GetById_NotFound_Returns404()
    {
        var controller = CreateController(new StubTaskService { TaskToReturn = null });

        var result = await controller.GetById(Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    // ---------- Create ----------

    [Fact]
    public async Task Create_Valid_Returns201_WithLocationHeader()
    {
        var task = MakeTask("New");
        var service = new RecordingCreateService(task);
        var controller = new TasksController(service);

        var result = await controller.Create(
            new CreateTaskRequest("New", "desc"), CancellationToken.None);

        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        Assert.Equal(201, created.StatusCode);
        Assert.Equal(nameof(TasksController.GetById), created.ActionName);
        Assert.Equal(task.Id, created.RouteValues!["id"]);

        var body = Assert.IsType<TaskResponse>(created.Value);
        Assert.Equal("New", body.Title);

        // the title reached the service unchanged
        Assert.Equal("New", service.ReceivedTitle);
        Assert.Equal("desc", service.ReceivedDescription);
    }

    // ---------- Update ----------

    [Fact]
    public async Task Update_Found_Returns200_WithPassedFields()
    {
        var task = MakeTask("updated");
        var service = new RecordingUpdateService(task);
        var controller = new TasksController(service);

        var result = await controller.Update(
            task.Id,
            new UpdateTaskRequest("updated", null, UserTaskStatus.InProgress),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(200, ok.StatusCode);

        Assert.Equal("updated", service.ReceivedTitle);
        Assert.Null(service.ReceivedDescription); // null = do not change
        Assert.Equal(UserTaskStatus.InProgress, service.ReceivedStatus);
    }

    [Fact]
    public async Task Update_NotFound_Returns404()
    {
        var controller = CreateController(new StubTaskService { TaskToReturn = null });

        var result = await controller.Update(
            Guid.NewGuid(), new UpdateTaskRequest(null, null, null), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    // ---------- Delete ----------

    [Fact]
    public async Task Delete_Existing_Returns204()
    {
        var controller = CreateController(new StubTaskService { DeleteResult = true });

        var result = await controller.Delete(Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
    }

    [Fact]
    public async Task Delete_Missing_Returns404()
    {
        var controller = CreateController(new StubTaskService { DeleteResult = false });

        var result = await controller.Delete(Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    // ---------- history (synchronous cross-service read) ----------

    [Fact]
    public async Task GetHistory_Found_Returns200_WithMappedEvents()
    {
        var taskId = Guid.NewGuid();
        var service = new StubTaskService
        {
            TaskToReturn = MakeTask("T"),
            History = new[]
            {
                new TaskChangedEvent(taskId, "Created", "T", UserTaskStatus.New, DateTime.UtcNow),
                new TaskChangedEvent(taskId, "Updated", "T", UserTaskStatus.Done, DateTime.UtcNow)
            }
        };
        var controller = CreateController(service);

        var result = await controller.GetHistory(taskId, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var events = Assert.IsAssignableFrom<IEnumerable<TaskEventResponse>>(ok.Value).ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal("Created", events[0].EventType);
        Assert.Equal("Updated", events[1].EventType);
    }

    [Fact]
    public async Task GetHistory_ExistingTaskWithoutEvents_Returns200_WithEmptyList()
    {
        // the task exists but has no events yet: an empty list is a valid answer
        var service = new StubTaskService { TaskToReturn = MakeTask("no events") };
        var controller = CreateController(service);

        var result = await controller.GetHistory(Guid.NewGuid(), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<TaskEventResponse>>(ok.Value));
    }

    [Fact]
    public async Task GetHistory_NonExistingTask_Returns404()
    {
        // a typo in the id must be distinguishable from a task with no history
        var controller = CreateController(new StubTaskService { TaskToReturn = null });

        var result = await controller.GetHistory(Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task GetHistory_ListenerUnavailable_Returns503()
    {
        // the synchronous read cannot be served locally: the client must be told
        // the listener is down rather than getting a misleading empty list
        var service = new StubTaskService
        {
            TaskToReturn = MakeTask("T"),
            ThrowOnHistory = new ListenerUnavailableException("listener down")
        };
        var controller = CreateController(service);

        var result = await controller.GetHistory(Guid.NewGuid(), CancellationToken.None);

        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(503, status.StatusCode);
    }

    // ---------- helpers ----------

    private static TaskItem MakeTask(string title, UserTaskStatus status = UserTaskStatus.New) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Description = null,
        Status = status,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private sealed class RecordingCreateService : ITaskService
    {
        private readonly TaskItem _task;
        public string? ReceivedTitle { get; private set; }
        public string? ReceivedDescription { get; private set; }

        public RecordingCreateService(TaskItem task) => _task = task;

        public Task<TaskItem> CreateAsync(string title, string? description, CancellationToken ct)
        {
            ReceivedTitle = title;
            ReceivedDescription = description;
            return Task.FromResult(_task);
        }

        public Task<TaskItem?> UpdateAsync(Guid id, string? t, string? d, UserTaskStatus? s, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingUpdateService : ITaskService
    {
        private readonly TaskItem _task;
        public string? ReceivedTitle { get; private set; }
        public string? ReceivedDescription { get; private set; }
        public UserTaskStatus? ReceivedStatus { get; private set; }

        public RecordingUpdateService(TaskItem task) => _task = task;

        public Task<TaskItem?> UpdateAsync(
            Guid id, string? title, string? description, UserTaskStatus? status, CancellationToken ct)
        {
            ReceivedTitle = title;
            ReceivedDescription = description;
            ReceivedStatus = status;
            return Task.FromResult<TaskItem?>(_task);
        }

        public Task<TaskItem> CreateAsync(string title, string? description, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
