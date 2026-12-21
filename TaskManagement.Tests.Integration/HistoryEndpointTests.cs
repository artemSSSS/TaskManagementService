using System.Net;
using TaskManagement.IntegrationTests.Fixtures;
using Xunit;

namespace TaskManagement.IntegrationTests;

/// <summary>
/// Integration tests for the synchronous history read:
/// GET /api/tasks/{id}/events.
///
/// The API distinguishes three outcomes so a client is never misled:
///  - 404 when the task itself does not exist (a typo in the id),
///  - 200 with an empty list when the task exists but has no history yet,
///  - 503 when the listener is unreachable (data cannot be produced locally).
/// </summary>
[Collection("integration")]
public sealed class HistoryEndpointTests
{
    private readonly StackFixture _stack;

    public HistoryEndpointTests(StackFixture stack) => _stack = stack;

    [Fact]
    public async Task History_NonExistingTask_Returns404_NotEmptyList()
    {
        // A random id: the task does not exist, so the history endpoint must not
        // pretend there is an (empty) history — it must report 404.
        var status = await Http.GetTaskHistoryStatusAsync(_stack.Api, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task History_DeletedTask_Returns404()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "history then delete");

        // wait until at least the Created event is visible, then delete the task
        await WaitForHistoryAsync(task.Id, minCount: 1);

        var deleted = await Http.DeleteStatusAsync(_stack.Api, $"/api/tasks/{task.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted);

        // the task is gone: its history endpoint reports 404 even though the
        // listener still holds the (now orphaned) events
        var status = await Http.GetTaskHistoryStatusAsync(_stack.Api, task.Id);
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task History_ExistingTask_ReturnsItsEventsSynchronously()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "history source");
        await Http.UpdateTaskAsync(_stack.Api, task.Id, "{\"status\":1}");

        var history = await WaitForHistoryAsync(task.Id, minCount: 2);

        Assert.Equal(2, history.Count);
        Assert.All(history, e => Assert.Equal(task.Id, e.TaskId));
        Assert.Contains(history, e => e.EventType == "Created");
        Assert.Contains(history, e => e.EventType == "Updated");
    }

    private async Task<List<EventDto>> WaitForHistoryAsync(Guid taskId, int minCount)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var history = new List<EventDto>();
        while (DateTime.UtcNow < deadline)
        {
            if (await Http.GetTaskHistoryStatusAsync(_stack.Api, taskId) == HttpStatusCode.OK)
            {
                history = await Http.GetTaskHistoryAsync(_stack.Api, taskId);
                if (history.Count >= minCount) return history;
            }
            await Task.Delay(1000);
        }
        return history;
    }
}
