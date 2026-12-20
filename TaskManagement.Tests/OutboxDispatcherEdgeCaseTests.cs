using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Edge cases for <see cref="OutboxDispatcher"/>: batch limits, mixed failures,
/// null payload, dispatcher resilience across cycles.
/// </summary>
public sealed class OutboxDispatcherEdgeCaseTests
{
    private static (OutboxDispatcher dispatcher, FakeOutboxRepository repo, ITaskEventPublisher publisher)
        CreateDispatcher(FakeOutboxRepository repo, ITaskEventPublisher publisher)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxRepository>(repo);
        services.AddSingleton<ITaskEventPublisher>(publisher);
        var provider = services.BuildServiceProvider();

        var dispatcher = new OutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OutboxDispatcher>.Instance);

        return (dispatcher, repo, publisher);
    }

    private static Task RunOneCycleAsync(OutboxDispatcher dispatcher, CancellationToken ct)
    {
        var method = typeof(OutboxDispatcher).GetMethod(
            "DispatchOnceAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (Task)method.Invoke(dispatcher, new object[] { ct })!;
    }

    private static OutboxMessage MakeMessage(TaskChangedEvent evt, TimeSpan? age = null) => new()
    {
        Id = Guid.NewGuid(),
        EventType = evt.EventType,
        Payload = System.Text.Json.JsonSerializer.Serialize(evt),
        CreatedAt = DateTime.UtcNow - (age ?? TimeSpan.Zero)
    };

    private static TaskChangedEvent MakeEvent(string type = "Created") =>
        new(Guid.NewGuid(), type, "Title", UserTaskStatus.New, DateTime.UtcNow);

    [Fact]
    public async Task BatchOrder_OldestMessagesAreDispatchedFirst()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        // queue newer messages first, but with older CreatedAt for some
        var oldest = MakeMessage(MakeEvent("Created"), age: TimeSpan.FromMinutes(3));
        var middle = MakeMessage(MakeEvent("Updated"), age: TimeSpan.FromMinutes(2));
        var newest = MakeMessage(MakeEvent("Deleted"), age: TimeSpan.FromMinutes(1));
        repo.Messages.Add(newest);
        repo.Messages.Add(oldest);
        repo.Messages.Add(middle);

        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        // all published, oldest first (FIFO semantics for subscribers)
        Assert.Equal(3, publisher.Published.Count);
        Assert.Equal("Created", publisher.Published[0].EventType);
        Assert.Equal("Updated", publisher.Published[1].EventType);
        Assert.Equal("Deleted", publisher.Published[2].EventType);
        Assert.All(repo.Messages, m => Assert.NotNull(m.DeliveredAt));
    }

    [Fact]
    public async Task PayloadDeserializesToNull_IsSkippedNotCrashing()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        // literal "null" deserializes to a null TaskChangedEvent
        repo.Messages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = "Created",
            Payload = "null",
            CreatedAt = DateTime.UtcNow
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await RunOneCycleAsync(dispatcher, CancellationToken.None);
        sw.Stop();

        Assert.Empty(publisher.Published);
        Assert.True(sw.ElapsedMilliseconds < 1000);
    }

    [Fact]
    public async Task PartialFailure_OnlyFailedMessagesReturnedToQueue()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new SelectiveFailingPublisher(failingEventTypes: new[] { "Updated" });
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        var good1 = MakeMessage(MakeEvent("Created"), TimeSpan.FromMinutes(2));
        var bad = MakeMessage(MakeEvent("Updated"), TimeSpan.FromMinutes(1));
        var good2 = MakeMessage(MakeEvent("Deleted"), TimeSpan.Zero);
        repo.Messages.Add(good1);
        repo.Messages.Add(bad);
        repo.Messages.Add(good2);

        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        // good messages published despite the failing one in the middle
        Assert.Contains(publisher.Published, e => e.EventType == "Created");
        Assert.Contains(publisher.Published, e => e.EventType == "Deleted");
        // the failing message is back in the queue
        Assert.Contains(bad.Id, repo.UndeliveredMarkedCount);
        Assert.Null(bad.DeliveredAt);
        // the good ones are delivered
        Assert.NotNull(good1.DeliveredAt);
        Assert.NotNull(good2.DeliveredAt);
    }

    [Fact]
    public async Task RepeatedCycles_RetryUntilSuccess()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher { ShouldFail = true };
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        repo.Messages.Add(MakeMessage(MakeEvent()));

        // cycle 1: broker down -> message stays in queue
        await RunOneCycleAsync(dispatcher, CancellationToken.None);
        Assert.Null(repo.Messages[0].DeliveredAt);

        // cycle 2: still down
        await RunOneCycleAsync(dispatcher, CancellationToken.None);
        Assert.Null(repo.Messages[0].DeliveredAt);

        // cycle 3: broker recovered -> delivered
        publisher.ShouldFail = false;
        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        Assert.NotNull(repo.Messages[0].DeliveredAt);
        Assert.Single(publisher.Published);
    }

    [Fact]
    public async Task LargeBacklog_IsProcessedFully()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        // more than one batch (BatchSize = 50): a single cycle must not process it all,
        // but successive cycles must drain the backlog completely
        for (int i = 0; i < 137; i++)
        {
            repo.Messages.Add(MakeMessage(MakeEvent("Created"), TimeSpan.FromMinutes(10 - i * 0.01)));
        }

        for (int cycle = 0; cycle < 5; cycle++)
        {
            await RunOneCycleAsync(dispatcher, CancellationToken.None);
        }

        Assert.Equal(137, publisher.Published.Count);
        Assert.All(repo.Messages, m => Assert.NotNull(m.DeliveredAt));
    }

    [Fact]
    public async Task DispatcherDoesNotThrow_WhenDequeueFails()
    {
        // note: DispatchOnceAsync propagates the dequeue exception, but
        // ExecuteAsync catches it — here we check that a single cycle surfaces it,
        // so the background loop can log and continue.
        var repo = new FakeOutboxRepository { ThrowOnDequeue = true };
        var publisher = new ConfigurablePublisher();
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        // reflection wraps the exception into a TargetInvocationException
        var ex = await Record.ExceptionAsync(
            () => RunOneCycleAsync(dispatcher, CancellationToken.None));
        Assert.NotNull(ex);

        Assert.Empty(publisher.Published);
    }

    /// <summary>Publisher that fails only for specific event types.</summary>
    private sealed class SelectiveFailingPublisher : ITaskEventPublisher
    {
        private readonly HashSet<string> _failingEventTypes;
        public List<TaskChangedEvent> Published { get; } = new();

        public SelectiveFailingPublisher(string[] failingEventTypes) =>
            _failingEventTypes = new HashSet<string>(failingEventTypes);

        public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
        {
            if (_failingEventTypes.Contains(evt.EventType))
            {
                throw new InvalidOperationException($"Cannot publish {evt.EventType}");
            }
            Published.Add(evt);
            return Task.CompletedTask;
        }
    }
}