using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Scalability tests for horizontal outbox delivery.
///
/// <para>In production several dispatcher instances run at once (one per pod). The
/// Variant-2 design makes that safe: the repository claims a batch under
/// <c>FOR UPDATE SKIP LOCKED</c> and holds the row locks for the whole
/// claim -&gt; publish -&gt; mark step, so two dispatchers never process the same
/// message and every message is delivered <b>exactly once</b>. These tests drive that
/// contract concurrently, both directly against the repository and end-to-end through
/// several <see cref="OutboxDispatcher"/> instances sharing one outbox.</para>
///
/// <para>The in-memory <see cref="FakeOutboxRepository"/> reproduces the SQL
/// semantics: the claim is atomic (a lock stands in for SKIP LOCKED) and the claimed
/// rows are held until the callback returns, so the tests are deterministic about
/// which dispatcher owns which message.</para>
/// </summary>
public sealed class MultiDispatcherTests
{
    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static OutboxDispatcher CreateDispatcher(
        FakeOutboxRepository repo, ITaskEventPublisher publisher)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxRepository>(repo);
        services.AddSingleton<ITaskEventPublisher>(publisher);
        var provider = services.BuildServiceProvider();

        return new OutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OutboxDispatcher>.Instance);
    }

    private static Task RunOneCycleAsync(OutboxDispatcher dispatcher, CancellationToken ct)
    {
        var method = typeof(OutboxDispatcher).GetMethod(
            "DispatchOnceAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (Task)method.Invoke(dispatcher, new object[] { ct })!;
    }

    /// <summary>
    /// Runs one repository claim/publish/mark cycle exactly like the dispatcher does
    /// (claim a small batch, publish each, mark delivered only on success). Running this
    /// from several workers concurrently is the "several dispatchers" scenario.
    /// </summary>
    private static Task<int> DispatchByRepositoryAsync(
        IOutboxRepository repo, ITaskEventPublisher publisher, int batch, CancellationToken ct) =>
        repo.DispatchPendingAsync(batch, async message =>
        {
            var evt = System.Text.Json.JsonSerializer.Deserialize<TaskChangedEvent>(message.Payload);
            if (evt is null) return false; // broken payload: leave pending (never lost)
            try
            {
                await publisher.PublishAsync(evt, ct);
                return true; // published -> the repository marks it delivered
            }
            catch
            {
                return false; // leave it pending for another dispatcher to retry
            }
        }, ct);

    /// <summary>
    /// Seeds <paramref name="count"/> distinct pending messages, oldest first.
    /// Each message carries a unique <c>TaskId</c> so "delivered exactly once" is
    /// checkable even when event types repeat.
    /// </summary>
    private static void Seed(FakeOutboxRepository repo, int count)
    {
        var createdAt = DateTime.UtcNow.AddMinutes(-count);
        for (int i = 0; i < count; i++)
        {
            var evt = new TaskChangedEvent(
                Guid.NewGuid(), "Created", $"Title-{i}", UserTaskStatus.New, DateTime.UtcNow);
            repo.Messages.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventType = evt.EventType,
                Payload = System.Text.Json.JsonSerializer.Serialize(evt),
                CreatedAt = createdAt
            });
            createdAt = createdAt.AddMilliseconds(1);
        }
    }

    /// <summary>
    /// Asserts every seeded message was published exactly once and marked delivered
    /// exactly once - the core "exactly-once under parallel dispatchers" invariant.
    /// </summary>
    private static void AssertDeliveredExactlyOnce(
        FakeOutboxRepository repo, ConfigurablePublisher publisher, int expected)
    {
        // published count matches, and no TaskId appears twice in the published stream
        Assert.Equal(expected, publisher.Published.Count);
        Assert.Equal(expected, publisher.Published.Select(e => e.TaskId).Distinct().Count());

        // every row is delivered, and each row was marked exactly once
        Assert.Equal(expected, repo.Messages.Count(m => m.DeliveredAt != null));
        Assert.Equal(expected, repo.DeliveredMarked.Distinct().Count());
        Assert.Empty(repo.Messages.Where(m => m.DeliveredAt == null));
    }

    // ---------------------------------------------------------------------
    // Direct repository contract (the scalability primitive)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ManyDispatchers_OnOneOutbox_EachMessageDeliveredExactlyOnce()
    {
        const int messages = 200;
        const int dispatchers = 8;
        const int batch = 20;      // small batch so dispatchers contend for the same rows
        const int iterations = 40; // more than enough cycles to drain the backlog

        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher(); // thread-safe
        Seed(repo, messages);

        var workers = Enumerable.Range(0, dispatchers).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < iterations; i++)
            {
                await DispatchByRepositoryAsync(repo, publisher, batch, CancellationToken.None);
            }
        })).ToArray();

        await Task.WhenAll(workers);

        AssertDeliveredExactlyOnce(repo, publisher, messages);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public async Task DispatcherCount_Scales_WithoutDuplicatingOrLosingEvents(int dispatchers)
    {
        const int messages = 100;
        const int batch = 10;
        const int iterations = 60;

        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        Seed(repo, messages);

        var workers = Enumerable.Range(0, dispatchers).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < iterations; i++)
            {
                await DispatchByRepositoryAsync(repo, publisher, batch, CancellationToken.None);
            }
        })).ToArray();

        await Task.WhenAll(workers);

        // the outcome is independent of how many dispatchers ran: exactly once, always
        AssertDeliveredExactlyOnce(repo, publisher, messages);
    }

    [Fact]
    public async Task ConcurrentDispatchers_NeverMarkOrPublishTheSameMessageTwice()
    {
        const int messages = 150;
        const int dispatchers = 12;
        const int batch = 15;
        const int iterations = 30;

        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        Seed(repo, messages);

        var workers = Enumerable.Range(0, dispatchers).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < iterations; i++)
            {
                await DispatchByRepositoryAsync(repo, publisher, batch, CancellationToken.None);
            }
        })).ToArray();

        await Task.WhenAll(workers);

        // no double-publish: each id shows up once in the "marked delivered" record too
        Assert.Equal(repo.DeliveredMarked.Count, repo.DeliveredMarked.Distinct().Count());
        Assert.Equal(messages, repo.DeliveredMarked.Distinct().Count());
        Assert.Equal(messages, publisher.Published.Select(e => e.TaskId).Distinct().Count());
    }

    // ---------------------------------------------------------------------
    // Resilience: one dispatcher failing must not strand its messages
    // ---------------------------------------------------------------------

    [Fact]
    public async Task FailingDispatcher_LeavesMessagesPending_AnotherDispatcherDeliversThem()
    {
        const int messages = 60;

        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher { ShouldFail = true }; // broker down
        Seed(repo, messages);

        // a whole round of dispatchers runs while the broker is down
        var downWorkers = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 20; i++)
            {
                await DispatchByRepositoryAsync(repo, publisher, batch: 10, CancellationToken.None);
            }
        })).ToArray();
        await Task.WhenAll(downWorkers);

        // nothing published, nothing marked delivered: every message is still pending
        Assert.Empty(publisher.Published);
        Assert.Empty(repo.DeliveredMarked);
        Assert.All(repo.Messages, m => Assert.Null(m.DeliveredAt));

        // broker recovers; a fresh set of dispatchers picks the same rows up
        publisher.ShouldFail = false;
        var upWorkers = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 20; i++)
            {
                await DispatchByRepositoryAsync(repo, publisher, batch: 10, CancellationToken.None);
            }
        })).ToArray();
        await Task.WhenAll(upWorkers);

        AssertDeliveredExactlyOnce(repo, publisher, messages);
    }

    [Fact]
    public async Task MixedSuccessAndFailure_HealthyDispatchersDrainWhatFailedOnesCouldNot()
    {
        const int messages = 90;

        var repo = new FakeOutboxRepository();

        // Half the dispatchers publish; the other half cannot (broker flap). Because
        // claims are exclusive, a message that a "down" dispatcher claims stays pending
        // and is retried by a healthy one in a later cycle - nothing is stranded.
        var healthy = new ConfigurablePublisher();
        var broken = new ConfigurablePublisher { ShouldFail = true };

        // Seed messages with unique TaskIds.
        var createdAt = DateTime.UtcNow.AddMinutes(-messages);
        for (int i = 0; i < messages; i++)
        {
            var evt = new TaskChangedEvent(
                Guid.NewGuid(), "Updated", $"T{i}", UserTaskStatus.InProgress, DateTime.UtcNow);
            repo.Messages.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventType = evt.EventType,
                Payload = System.Text.Json.JsonSerializer.Serialize(evt),
                CreatedAt = createdAt
            });
            createdAt = createdAt.AddMilliseconds(1);
        }

        var workers = new List<Task>();
        for (int d = 0; d < 8; d++)
        {
            var pub = d % 2 == 0 ? healthy : broken;
            workers.Add(Task.Run(async () =>
            {
                for (int i = 0; i < 40; i++)
                {
                    await DispatchByRepositoryAsync(repo, pub, batch: 10, CancellationToken.None);
                }
            }));
        }
        await Task.WhenAll(workers);

        // every message ends up delivered exactly once by the healthy publishers
        AssertDeliveredExactlyOnce(repo, healthy, messages);
    }

    // ---------------------------------------------------------------------
    // End-to-end through the real dispatcher instances
    // ---------------------------------------------------------------------

    [Fact]
    public async Task SeveralDispatchers_ThroughTheRealDispatcher_DeliverEveryMessageExactlyOnce()
    {
        // More than one BatchSize (50) worth of rows, so at least two dispatcher
        // instances have to claim their own batch - i.e. the work is genuinely split.
        const int messages = 130;
        const int dispatchers = 4;
        const int cyclesPerDispatcher = 3;

        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        Seed(repo, messages);

        var runners = Enumerable.Range(0, dispatchers).Select(_ => Task.Run(async () =>
        {
            var dispatcher = CreateDispatcher(repo, publisher);
            for (int i = 0; i < cyclesPerDispatcher; i++)
            {
                await RunOneCycleAsync(dispatcher, CancellationToken.None);
            }
        })).ToArray();

        await Task.WhenAll(runners);

        AssertDeliveredExactlyOnce(repo, publisher, messages);
    }

    [Fact]
    public async Task SeveralDispatchers_WithBrokerDown_ThenUp_DeliverEveryMessageExactlyOnce()
    {
        const int messages = 120;
        const int dispatchers = 4;

        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher { ShouldFail = true };
        Seed(repo, messages);

        // round 1: broker down -> the whole thing stays pending
        var down = Enumerable.Range(0, dispatchers).Select(_ => Task.Run(async () =>
        {
            var dispatcher = CreateDispatcher(repo, publisher);
            for (int i = 0; i < 3; i++)
            {
                await RunOneCycleAsync(dispatcher, CancellationToken.None);
            }
        })).ToArray();
        await Task.WhenAll(down);

        Assert.Empty(publisher.Published);
        Assert.All(repo.Messages, m => Assert.Null(m.DeliveredAt));

        // round 2: broker up -> several dispatchers drain it exactly once
        publisher.ShouldFail = false;
        var up = Enumerable.Range(0, dispatchers).Select(_ => Task.Run(async () =>
        {
            var dispatcher = CreateDispatcher(repo, publisher);
            for (int i = 0; i < 3; i++)
            {
                await RunOneCycleAsync(dispatcher, CancellationToken.None);
            }
        })).ToArray();
        await Task.WhenAll(up);

        AssertDeliveredExactlyOnce(repo, publisher, messages);
    }
}
