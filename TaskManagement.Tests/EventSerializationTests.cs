using System.Text.Json;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Тесты контракта сериализации: payload события в outbox должен
/// round-trip'иться без потерь, иначе события молча теряются при диспетчеризации.
/// </summary>
public sealed class EventSerializationTests
{
    [Fact]
    public void TaskChangedEvent_RoundTrips_WithoutLoss()
    {
        var original = new TaskChangedEvent(
            Guid.NewGuid(),
            "Updated",
            "Buy milk and bread",
            UserTaskStatus.InProgress,
            new DateTime(2024, 1, 15, 10, 30, 45, DateTimeKind.Utc));

        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<TaskChangedEvent>(json);

        Assert.NotNull(restored);
        Assert.Equal(original.TaskId, restored!.TaskId);
        Assert.Equal(original.EventType, restored.EventType);
        Assert.Equal(original.Title, restored.Title);
        Assert.Equal(original.Status, restored.Status);
        Assert.Equal(original.OccurredAt, restored.OccurredAt);
    }

    [Theory]
    [InlineData("Created")]
    [InlineData("Updated")]
    [InlineData("Deleted")]
    public void TaskChangedEvent_SupportsAllEventTypes(string eventType)
    {
        var evt = new TaskChangedEvent(Guid.NewGuid(), eventType, "T", UserTaskStatus.Done, DateTime.UtcNow);

        var json = JsonSerializer.Serialize(evt);
        var restored = JsonSerializer.Deserialize<TaskChangedEvent>(json);

        Assert.Equal(eventType, restored!.EventType);
    }

    [Fact]
    public void TaskChangedEvent_StatusSerializesAsInteger_AndDeserializesCorrectly()
    {
        foreach (UserTaskStatus status in Enum.GetValues<UserTaskStatus>())
        {
            var evt = new TaskChangedEvent(Guid.NewGuid(), "Updated", "T", status, DateTime.UtcNow);

            var json = JsonSerializer.Serialize(evt);
            var restored = JsonSerializer.Deserialize<TaskChangedEvent>(json);

            Assert.Equal(status, restored!.Status);
        }
    }
}