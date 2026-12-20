using System.Text.Json;
using System.Text.Json.Serialization;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Domain-level contract tests: enum stability (statuses are persisted and
/// transmitted over the wire — changing their numeric values would break
/// stored data and clients) and event JSON shape.
/// </summary>
public sealed class TaskItemDomainTests
{
    [Fact]
    public void UserTaskStatus_NumericValues_AreStable()
    {
        // these values are stored in the database and used by API clients:
        // do not renumber without a migration plan
        Assert.Equal(0, (int)UserTaskStatus.New);
        Assert.Equal(1, (int)UserTaskStatus.InProgress);
        Assert.Equal(2, (int)UserTaskStatus.Done);
        Assert.Equal(3, Enum.GetValues<UserTaskStatus>().Length);
    }

    [Fact]
    public void TaskChangedEvent_Json_HasStablePropertyNames()
    {
        var evt = new TaskChangedEvent(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "Created",
            "T",
            UserTaskStatus.New,
            new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var json = JsonSerializer.Serialize(evt);
        using var doc = JsonDocument.Parse(json);

        // the wire format must be stable for cross-service compatibility
        foreach (var name in new[] { "TaskId", "EventType", "Title", "Status", "OccurredAt" })
        {
            Assert.True(doc.RootElement.TryGetProperty(name, out _),
                $"Property '{name}' is missing from the event JSON: {json}");
        }
    }

    [Fact]
    public void TaskChangedEvent_Deserialize_UnknownPropertyIsIgnored_NotFatal()
    {
        // forward compatibility: a newer producer may add fields;
        // an older consumer must not crash
        var json = """
            {"TaskId":"22222222-2222-2222-2222-222222222222","EventType":"Created",
             "Title":"T","Status":1,"OccurredAt":"2025-01-01T00:00:00Z",
             "SomethingNewFromFuture":"whatever"}
            """;

        var evt = JsonSerializer.Deserialize<TaskChangedEvent>(json);

        Assert.NotNull(evt);
        Assert.Equal("Created", evt!.EventType);
        Assert.Equal(UserTaskStatus.InProgress, evt.Status);
    }

    [Fact]
    public void TaskChangedEvent_Deserialize_EmptyJson_ReturnsNull()
    {
        var evt = JsonSerializer.Deserialize<TaskChangedEvent>("null");
        Assert.Null(evt);
    }

    [Fact]
    public void TaskItem_DefaultStatus_IsNew()
    {
        var task = new TaskItem();

        Assert.Equal(UserTaskStatus.New, task.Status);
        Assert.Equal(string.Empty, task.Title);
        Assert.Null(task.Description);
    }

    [Fact]
    public void TaskItem_StatusRoundTripsThroughJson_AsNumber()
    {
        // the API transmits status as a number; the event payload uses the same representation
        var evt = new TaskChangedEvent(Guid.NewGuid(), "Updated", "T", UserTaskStatus.Done, DateTime.UtcNow);

        var json = JsonSerializer.Serialize(evt);

        Assert.Contains("\"Status\":2", json);
    }
}