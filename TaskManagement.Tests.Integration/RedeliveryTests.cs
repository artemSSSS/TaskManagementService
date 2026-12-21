using System.Net;
using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using TaskManagement.IntegrationTests.Fixtures;
using Xunit;

namespace TaskManagement.IntegrationTests;

/// <summary>
/// Integration tests for the at-least-once delivery guarantee.
///
/// RabbitMQ delivers at least once: a message can be redelivered (a requeue after a
/// failed ack, or an outbox retry whose publish confirmation was lost). The consumer
/// is therefore idempotent, keyed on the event's EventId. These tests publish events
/// straight onto the broker — bypassing the API — to reproduce a redelivery and prove
/// the listener stores each logical event exactly once.
/// </summary>
[Collection("integration")]
public sealed class RedeliveryTests
{
    private readonly StackFixture _stack;

    public RedeliveryTests(StackFixture stack) => _stack = stack;

    [Fact]
    public async Task RedeliveredEvent_SameEventId_IsStoredOnlyOnce()
    {
        var taskId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var payload = BuildEventJson(taskId, eventId, "Created", "redelivery probe");

        // publish the very same message twice: a broker redelivery
        Publish(payload);
        Publish(payload);

        var events = await WaitForEventsAsync(taskId, minCount: 1, timeoutSeconds: 20);

        // dedup by EventId: two deliveries in, one stored event out
        Assert.Single(events);
        Assert.Equal("Created", events[0].EventType);
    }

    [Fact]
    public async Task DistinctEvents_SameTaskId_BothStored()
    {
        // dedup must key on EventId, not TaskId: two different changes to the same
        // task are two independent events and both must be kept.
        var taskId = Guid.NewGuid();
        Publish(BuildEventJson(taskId, Guid.NewGuid(), "Created", "distinct probe"));
        Publish(BuildEventJson(taskId, Guid.NewGuid(), "Updated", "distinct probe"));

        var events = await WaitForEventsAsync(taskId, minCount: 2, timeoutSeconds: 20);

        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.EventType == "Created");
        Assert.Contains(events, e => e.EventType == "Updated");
    }

    [Fact]
    public async Task RedeliveryBurst_IsCollapsedToASingleEvent()
    {
        // a channel with a flaky ack can redeliver several times; all repeats
        // must collapse into exactly one stored event.
        var taskId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var payload = BuildEventJson(taskId, eventId, "Updated", "burst probe");

        for (int i = 0; i < 5; i++) Publish(payload);

        var events = await WaitForEventsAsync(taskId, minCount: 1, timeoutSeconds: 20);

        Assert.Single(events);
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Serializes an event exactly like the production publisher does (default
    /// System.Text.Json, PascalCase property names) so the listener binds it.
    /// </summary>
    private static byte[] BuildEventJson(Guid taskId, Guid eventId, string eventType, string title)
    {
        var evt = new
        {
            TaskId = taskId,
            EventType = eventType,
            Title = title,
            Status = 0, // New
            OccurredAt = DateTime.UtcNow,
            EventId = eventId
        };
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(evt));
    }

    /// <summary>Publishes a raw body to the shared task-events queue with a fresh connection.</summary>
    private static void Publish(byte[] body)
    {
        var factory = new ConnectionFactory
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "guest",
            Password = "guest"
        };

        using var connection = factory.CreateConnection();
        using var channel = connection.CreateModel();
        channel.QueueDeclare(
            queue: "task-events",
            durable: true,
            exclusive: false,
            autoDelete: false);

        var props = channel.CreateBasicProperties();
        props.Persistent = true;
        channel.BasicPublish(
            exchange: string.Empty,
            routingKey: "task-events",
            basicProperties: props,
            body: body);
    }

    /// <summary>Polls the listener until at least minCount events for the task are visible.</summary>
    private async Task<List<EventDto>> WaitForEventsAsync(Guid taskId, int minCount, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var result = new List<EventDto>();
        while (DateTime.UtcNow < deadline)
        {
            result = (await Http.GetListenerEventsAsync(_stack.Listener))
                .Where(e => e.TaskId == taskId)
                .ToList();
            if (result.Count >= minCount) return result;
            await Task.Delay(1000);
        }
        return result;
    }
}
