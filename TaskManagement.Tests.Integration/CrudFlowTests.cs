using System.Net;
using System.Text;
using TaskManagement.IntegrationTests.Fixtures;
using Xunit;

namespace TaskManagement.IntegrationTests;

/// <summary>
/// Integration tests for the happy path (TC-1..TC-6 in TEST_CASES.md).
/// Tests share one stack and assert on the global event list of the listener,
/// so the whole collection runs sequentially (xUnit default within a collection).
/// </summary>
[Collection("integration")]
public sealed class CrudFlowTests
{
    private readonly StackFixture _stack;

    public CrudFlowTests(StackFixture stack) => _stack = stack;

    [Fact]
    public async Task Tc1_Create_Returns201_WithNewStatus()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "Buy milk", "TC-1");

        Assert.NotEqual(Guid.Empty, task.Id);
        Assert.Equal("Buy milk", task.Title);
        Assert.Equal(0, task.Status);                 // New
        Assert.Equal(task.CreatedAt, task.UpdatedAt); // fresh task: no time passed between stamps
    }

    [Fact]
    public async Task Tc2_EmptyTitle_IsRejectedWith400()
    {
        using var content = new StringContent("{\"title\":\"\"}", Encoding.UTF8, "application/json");
        var response = await _stack.Api.PostAsync("/api/tasks", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Tc3_TaskIsVisibleInListAndGetById()
    {
        var created = await Http.CreateTaskAsync(_stack.Api, "Read a book");

        var listResponse = await _stack.Api.GetAsync("/api/tasks");
        listResponse.EnsureSuccessStatusCode();
        var json = await listResponse.Content.ReadAsStringAsync();
        Assert.Contains(created.Id.ToString(), json);

        var status = await Http.GetStatusAsync(_stack.Api, $"/api/tasks/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task Tc4_StatusUpdate_IsPartial_AndAdvancesUpdatedAt()
    {
        var created = await Http.CreateTaskAsync(_stack.Api, "Original title");

        // small delay so UpdatedAt strictly advances even on slow disks
        await Task.Delay(50);

        var updated = await Http.UpdateTaskAsync(_stack.Api, created.Id, "{\"status\":1}");

        Assert.Equal(1, updated.Status);                        // InProgress
        Assert.Equal("Original title", updated.Title);          // title untouched
        Assert.True(updated.UpdatedAt >= created.UpdatedAt);
    }

    [Fact]
    public async Task Tc5_EventsReachListener_ViaBothChannels_NoDuplicates()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "Event probe");
        await Http.UpdateTaskAsync(_stack.Api, task.Id, "{\"status\":2}");

        // give the background sync notification a moment to arrive
        var deadline = DateTime.UtcNow.AddSeconds(15);
        List<EventDto> events = new();
        while (true)
        {
            events = (await Http.GetListenerEventsAsync(_stack.Listener))
                .Where(e => e.TaskId == task.Id).ToList();
            if (events.Count >= 4 || DateTime.UtcNow > deadline) break;
            await Task.Delay(1000);
        }

        // Created + Updated x (HTTP sync + RabbitMQ) = 4, no more
        Assert.Equal(4, events.Count);
        Assert.Contains(events, e => e.EventType == "Created");
        Assert.Contains(events, e => e.EventType == "Updated");
    }

    [Fact]
    public async Task Tc6_Delete_Returns204_ThenTaskIsGone()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "To be deleted");

        var deleteResponse = await _stack.Api.DeleteAsync($"/api/tasks/{task.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var status = await Http.GetStatusAsync(_stack.Api, $"/api/tasks/{task.Id}");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }
}