using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>In-memory stub of the outbox repository.</summary>
public sealed class FakeOutboxRepository : IOutboxRepository
{
    public List<OutboxMessage> Messages { get; } = new();
    public List<Guid> UndeliveredMarkedCount { get; } = new();
    public bool ThrowOnDequeue { get; set; }

    public Task<IReadOnlyList<OutboxMessage>> DequeueUndeliveredAsync(int batch, CancellationToken ct)
    {
        if (ThrowOnDequeue) throw new InvalidOperationException("DB unavailable");

        var batchList = Messages
            .Where(x => x.DeliveredAt == null)
            .OrderBy(x => x.CreatedAt)
            .Take(batch)
            .ToList();

        foreach (var message in batchList)
        {
            message.DeliveredAt = DateTime.UtcNow; // simulate "marked as in-flight"
        }

        return Task.FromResult<IReadOnlyList<OutboxMessage>>(batchList);
    }

    public Task MarkUndeliveredAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var idList = ids.ToList();
        UndeliveredMarkedCount.AddRange(idList);
        foreach (var message in Messages)
        {
            if (idList.Contains(message.Id))
            {
                message.DeliveredAt = null;
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>Test-controlled publisher: success/failure is configurable.</summary>
public sealed class ConfigurablePublisher : ITaskEventPublisher
{
    public List<TaskChangedEvent> Published { get; } = new();
    public bool ShouldFail { get; set; }

    public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        if (ShouldFail) throw new InvalidOperationException("RabbitMQ unavailable");
        Published.Add(evt);
        return Task.CompletedTask;
    }
}

public sealed class OutboxDispatcherTests
{
    private static (OutboxDispatcher dispatcher, FakeOutboxRepository repo, ConfigurablePublisher publisher)
        CreateDispatcher(FakeOutboxRepository repo, ConfigurablePublisher publisher)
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

    /// <summary>Runs a single DispatchOnceAsync cycle via reflection (private method).</summary>
    private static Task RunOneCycleAsync(OutboxDispatcher dispatcher, CancellationToken ct)
    {
        var method = typeof(OutboxDispatcher).GetMethod(
            "DispatchOnceAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (Task)method.Invoke(dispatcher, new object[] { ct })!;
    }

    [Fact]
    public async Task DispatchOnce_PublishesAndMarksDelivered()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        var evt = new TaskChangedEvent(Guid.NewGuid(), "Created", "Title", UserTaskStatus.New, DateTime.UtcNow);
        repo.Messages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = "Created",
            Payload = System.Text.Json.JsonSerializer.Serialize(evt),
            CreatedAt = DateTime.UtcNow
        });

        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        Assert.Single(publisher.Published);
        Assert.Equal("Created", publisher.Published[0].EventType);
        // the message is marked as delivered (DeliveredAt != null)
        Assert.NotNull(repo.Messages[0].DeliveredAt);
    }

    [Fact]
    public async Task DispatchOnce_PublishFailure_ReturnsMessageToQueue()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher { ShouldFail = true };
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        var evt = new TaskChangedEvent(Guid.NewGuid(), "Updated", "Title", UserTaskStatus.InProgress, DateTime.UtcNow);
        var msgId = Guid.NewGuid();
        repo.Messages.Add(new OutboxMessage
        {
            Id = msgId,
            EventType = "Updated",
            Payload = System.Text.Json.JsonSerializer.Serialize(evt),
            CreatedAt = DateTime.UtcNow
        });

        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        Assert.Empty(publisher.Published);
        // the message is returned to the queue for retry
        Assert.Contains(msgId, repo.UndeliveredMarkedCount);
        Assert.Null(repo.Messages[0].DeliveredAt);
    }

    [Fact]
    public async Task DispatchOnce_InvalidPayload_DoesNotBlockOtherMessages()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        // broken payload — cannot be deserialized
        repo.Messages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = "Broken",
            Payload = "not-json",
            CreatedAt = DateTime.UtcNow.AddMinutes(-2)
        });

        var goodEvt = new TaskChangedEvent(Guid.NewGuid(), "Deleted", "Title", UserTaskStatus.Done, DateTime.UtcNow);
        repo.Messages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = "Deleted",
            Payload = System.Text.Json.JsonSerializer.Serialize(goodEvt),
            CreatedAt = DateTime.UtcNow.AddMinutes(-1)
        });

        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        // the valid message is processed, the broken one is skipped without blocking
        Assert.Single(publisher.Published);
        Assert.Equal("Deleted", publisher.Published[0].EventType);
    }

    [Fact]
    public async Task DispatchOnce_EmptyQueue_DoesNothing()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        Assert.Empty(publisher.Published);
    }
}