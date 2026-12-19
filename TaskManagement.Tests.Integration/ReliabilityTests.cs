using System.Net;
using TaskManagement.IntegrationTests.Fixtures;
using Xunit;

namespace TaskManagement.IntegrationTests;

/// <summary>
/// Reliability integration tests (TC-7, TC-8 in TEST_CASES.md):
/// kill RabbitMQ / the listener, verify that business operations keep working
/// and that events are eventually delivered after recovery.
/// </summary>
[Collection("integration")]
public sealed class ReliabilityTests
{
    private readonly StackFixture _stack;

    public ReliabilityTests(StackFixture stack) => _stack = stack;

    [Fact]
    public async Task Tc7_DeadRabbitMq_DoesNotBreakApi_EventsSurviveInOutbox()
    {
        // 1. Kill the broker
        await _stack.RunComposeAsync("stop", "rabbitmq");

        // Warm-up request: the first publish after the broker dies must wait for
        // the connection timeout; measuring the cold request is not representative.
        await Http.CreateTaskAsync(_stack.Api, "Warmup", "Ignored");

        TaskDto task;
        try
        {
            // 2. The API still creates tasks quickly despite the dead broker
            var sw = System.Diagnostics.Stopwatch.StartNew();
            task = await Http.CreateTaskAsync(
                _stack.Api, "Survivor", "Created while RabbitMQ is down");
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 5000,
                $"Response took {sw.ElapsedMilliseconds} ms - dead broker delays the request");
            Assert.NotEqual(Guid.Empty, task.Id);

            // 3. The listener healthcheck honestly reports the broker degradation
            var listenerHealth = await Http.GetStatusAsync(_stack.Listener, "/health");
            Assert.NotEqual(HttpStatusCode.OK, listenerHealth);
        }
        finally
        {
            // Always restore the broker so other tests are not affected on failure
            await _stack.RunComposeAsync("start", "rabbitmq");
        }

        // 4. After recovery the event must reach the listener via RabbitMQ (outbox dispatcher)
        var survivorEvent = await WaitForEventAsync(task.Id, timeoutSeconds: 45);
        Assert.Contains(survivorEvent, e => e.EventType == "Created");

        // 5. The outbox must fully drain eventually. Do not check right after step 4:
        // the event can arrive via the fast sync channel while the dispatcher still
        // has queued messages to publish (5s poll cycle), so poll until the deadline.
        var undelivered = await WaitforOutboxToDrainAsync(timeoutSeconds: 30);
        Assert.Equal("0", undelivered.Trim());
    }

    [Fact]
    public async Task Tc8_DeadListener_DoesNotBreakOperation_EventRedeliveredAfterRecovery()
    {
        // 1. Kill the listener
        await _stack.RunComposeAsync("stop", "listener");

        TaskDto task;
        try
        {
            // 2. The API responds fast; sync retries run in the background
            var sw = System.Diagnostics.Stopwatch.StartNew();
            task = await Http.CreateTaskAsync(
                _stack.Api, "Listener down", "Sync notify must not break the request");
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 2000,
                $"Response took {sw.ElapsedMilliseconds} ms - waiting for the dead listener blocks the request");

            // 3. API health is unaffected by the listener
            var apiHealth = await Http.GetStatusAsync(_stack.Api, "/health");
            Assert.Equal(HttpStatusCode.OK, apiHealth);
        }
        finally
        {
            await _stack.RunComposeAsync("start", "listener");
        }

        // 4. After the listener comes back the event arrives via RabbitMQ
        var events = await WaitForEventAsync(task.Id, timeoutSeconds: 45);
        Assert.Contains(events, e => e.EventType == "Created");
    }

    /// <summary>Polls the database until no undelivered outbox messages remain.</summary>
    private async Task<string> WaitforOutboxToDrainAsync(int timeoutSeconds)
    {
        const string sql = "SELECT count(*) FROM \"OutboxMessages\" WHERE \"DeliveredAt\" IS NULL;";

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        string count = "";
        while (DateTime.UtcNow < deadline)
        {
            count = (await _stack.RunPsqlAsync(sql)).Trim();
            if (count == "0") return count;
            await Task.Delay(2000);
        }
        return count;
    }

    /// <summary>Polls the listener until an event for the given task appears or times out.</summary>
    private async Task<List<EventDto>> WaitForEventAsync(Guid taskId, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        List<EventDto> result = new();
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                result = (await Http.GetListenerEventsAsync(_stack.Listener))
                    .Where(e => e.TaskId == taskId).ToList();
                if (result.Count > 0) return result;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // listener still restarting
            }
            await Task.Delay(2000);
        }
        return result;
    }
}