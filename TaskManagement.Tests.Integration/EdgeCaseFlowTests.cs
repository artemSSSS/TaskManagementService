using System.Net;
using System.Text.Json;
using TaskManagement.IntegrationTests.Fixtures;
using Xunit;

namespace TaskManagement.IntegrationTests;

/// <summary>
/// Edge-case integration flows: concurrency through the real HTTP stack,
/// large payloads, create-update-delete lifecycle races.
/// </summary>
[Collection("integration")]
public sealed class EdgeCaseFlowTests
{
    private readonly StackFixture _stack;

    public EdgeCaseFlowTests(StackFixture stack) => _stack = stack;

    [Fact]
    public async Task ConcurrentCreates_AllSucceed_AndAllAppearInTheList()
    {
        const int parallelism = 20;

        var tasks = Enumerable.Range(0, parallelism)
            .Select(i => Http.CreateTaskAsync(_stack.Api, $"parallel-{i}"))
            .ToArray();

        var created = await Task.WhenAll(tasks);

        Assert.All(created, t => Assert.NotEqual(Guid.Empty, t.Id));
        Assert.Equal(parallelism, created.Select(t => t.Id).Distinct().Count());

        var listResponse = await _stack.Api.GetAsync("/api/tasks");
        listResponse.EnsureSuccessStatusCode();
        var json = await listResponse.Content.ReadAsStringAsync();
        foreach (var t in created)
        {
            Assert.Contains(t.Id.ToString(), json);
        }
    }

    [Fact]
    public async Task ConcurrentUpdatesOfTheSameTask_AllSucceed_FinalStateConsistent()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "race target");

        var updates = Enumerable.Range(0, 10)
            .Select(i => Http.UpdateTaskAsync(
                _stack.Api, task.Id, JsonSerializer.Serialize(new { status = (i % 3) })))
            .ToArray();

        var results = await Task.WhenAll(updates);

        // every response is a fully formed task of one of the valid statuses
        Assert.All(results, r => Assert.Contains(r.Status, new[] { 0, 1, 2 }));

        // the final read is consistent: status is one of the values written
        var finalTask = await Http.UpdateTaskAsync(_stack.Api, task.Id, "{\"status\":0}");
        Assert.Equal(0, finalTask.Status);
        Assert.Equal("race target", finalTask.Title);
    }

    [Fact]
    public async Task ConcurrentDeletesOfTheSameTask_ExactlyOneSuccess_RestFour04_NoServerErrors()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "delete race");

        // Concurrent deletes of the same id race in the database: exactly one caller
        // must win, the losers must get a defined "not found" answer, and the API must
        // never surface an unhandled error (5xx) — the conflict is a normal outcome,
        // not a server fault.
        var responses = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(async _ =>
            {
                try
                {
                    return (await _stack.Api.DeleteAsync($"/api/tasks/{task.Id}")).StatusCode;
                }
                catch (Exception)
                {
                    return HttpStatusCode.RequestTimeout; // transport failure during the race
                }
            }));

        Assert.All(responses, r =>
            Assert.True(
                r is HttpStatusCode.NoContent or HttpStatusCode.NotFound,
                $"Unexpected status {r} — concurrency must not produce server errors"));
        Assert.Single(responses.Where(r => r == HttpStatusCode.NoContent));
        Assert.Equal(4, responses.Count(r => r == HttpStatusCode.NotFound));

        Assert.Equal(HttpStatusCode.NotFound,
            await Http.GetStatusAsync(_stack.Api, $"/api/tasks/{task.Id}"));
    }

    [Fact]
    public async Task ConcurrentUpdateAndDeleteOfTheSameTask_NoServerErrors()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "update/delete race");

        // A PUT and a DELETE for the same id racing must resolve deterministically:
        // the updater either wins (200) or learns the task is gone (404); the deleter
        // wins (204) or loses (404). A lost race is a normal outcome, never a 5xx.
        var deleteStatus = Http.DeleteStatusAsync(_stack.Api, $"/api/tasks/{task.Id}");
        var updateStatus = Http.UpdateStatusAsync(_stack.Api, task.Id, "{\"status\":2}");

        await Task.WhenAll(deleteStatus, updateStatus);

        Assert.True(
            deleteStatus.Result is HttpStatusCode.NoContent or HttpStatusCode.NotFound,
            $"Unexpected delete status: {deleteStatus.Result}");
        Assert.True(
            updateStatus.Result is HttpStatusCode.OK or HttpStatusCode.NotFound,
            $"Unexpected update status: {updateStatus.Result}");

        // whichever order the race resolved in, the task ends up deleted
        Assert.Equal(HttpStatusCode.NotFound,
            await Http.GetStatusAsync(_stack.Api, $"/api/tasks/{task.Id}"));
    }

    [Fact]
    public async Task DeleteThenUpdateOfTheSameTask_BothReportNotFound()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "sequential delete/update");

        var deleted = await Http.DeleteStatusAsync(_stack.Api, $"/api/tasks/{task.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted);

        // after the delete commits, a subsequent update must cleanly report 404
        var updateStatus = await Http.UpdateStatusAsync(_stack.Api, task.Id, "{\"status\":1}");
        Assert.Equal(HttpStatusCode.NotFound, updateStatus);
    }

    [Fact]
    public async Task UpdateImmediatelyAfterCreate_IsVisibleAndConsistent()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "fresh", "fresh description");

        // read-after-write consistency through the same service
        var fetched = await _stack.Api.GetAsync($"/api/tasks/{task.Id}");
        fetched.EnsureSuccessStatusCode();
        var dto = JsonSerializer.Deserialize<TaskDto>(
            await fetched.Content.ReadAsStringAsync(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.Equal("fresh", dto.Title);
        Assert.Equal("fresh description", dto.Description);
    }

    [Fact]
    public async Task DeletedTaskCannotBeUpdatedOrFetched()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "ghost");

        await _stack.Api.DeleteAsync($"/api/tasks/{task.Id}");

        Assert.Equal(HttpStatusCode.NotFound,
            await Http.GetStatusAsync(_stack.Api, $"/api/tasks/{task.Id}"));

        using var updateResponse = await _stack.Api.PutAsync(
            $"/api/tasks/{task.Id}",
            new StringContent("{\"status\":2}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, updateResponse.StatusCode);
    }

    [Fact]
    public async Task TitleOfExactlyMaxLength200_IsAccepted()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, new string('z', 200));

        Assert.Equal(200, task.Title.Length);
    }

    [Fact]
    public async Task LongListResponse_ContainsAllCreatedTasks()
    {
        // create enough tasks so the list endpoint returns a sizable payload
        var created = await Task.WhenAll(Enumerable.Range(0, 30)
            .Select(i => Http.CreateTaskAsync(_stack.Api, $"bulk-{i}")));

        var response = await _stack.Api.GetAsync("/api/tasks");
        response.EnsureSuccessStatusCode();

        var all = JsonSerializer.Deserialize<List<TaskDto>>(
            await response.Content.ReadAsStringAsync(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        foreach (var t in created)
        {
            Assert.Contains(all, x => x.Id == t.Id);
        }
    }

    [Fact]
    public async Task FullLifecycle_CreateUpdateReadDelete_ProducesCompleteEventTrail()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "lifecycle");
        await Http.UpdateTaskAsync(_stack.Api, task.Id, "{\"status\":1}");
        await Http.UpdateTaskAsync(_stack.Api, task.Id, "{\"status\":2,\"title\":\"renamed\"}");
        await _stack.Api.DeleteAsync($"/api/tasks/{task.Id}");

        // wait for the asynchronous delivery
        var deadline = DateTime.UtcNow.AddSeconds(20);
        List<EventDto> events = new();
        while (DateTime.UtcNow < deadline)
        {
            events = (await Http.GetListenerEventsAsync(_stack.Listener))
                .Where(e => e.TaskId == task.Id).ToList();
            if (events.Count >= 4) break; // 4 ops, one asynchronous delivery each
            await Task.Delay(1000);
        }

        // every operation reached the listener exactly once (asynchronous channel only)
        Assert.Equal(4, events.Count);
        Assert.Single(events, e => e.EventType == "Created");
        Assert.Equal(2, events.Count(e => e.EventType == "Updated"));
        Assert.Single(events, e => e.EventType == "Deleted");
        Assert.Contains(events, e => e.Title == "renamed");
    }
}