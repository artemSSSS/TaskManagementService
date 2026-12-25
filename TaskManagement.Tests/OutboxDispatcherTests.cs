using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// In-memory stub of the outbox repository that mimics the real SQL semantics:
/// claiming a batch is atomic (a lock stands in for FOR UPDATE SKIP LOCKED) and holds
/// the rows until the callback has run, so parallel dispatchers never take the same
/// message. A message is marked delivered only after its callback returned true.
/// </summary>
public class FakeOutboxRepository : IOutboxRepository
{
    private readonly object _gate = new();
    private readonly HashSet<Guid> _inFlight = new();

    public List<OutboxMessage> Messages { get; } = new();
    public List<Guid> DeliveredMarked { get; } = new();
    public bool ThrowOnClaim { get; set; }

    /// <summary>Per-message publish attempts observed by the repository (for diagnostics).</summary>
    public int ClaimCalls { get; private set; }

    public async Task<int> DispatchPendingAsync(
        int batch,
        Func<OutboxMessage, Task<bool>> dispatch,
        CancellationToken ct)
    {
        List<OutboxMessage> claimed;
        lock (_gate)
        {
            if (ThrowOnClaim) throw new InvalidOperationException("DB unavailable");
            ClaimCalls++;

            claimed = Messages
                .Where(x => x.DeliveredAt == null && !_inFlight.Contains(x.Id))
                .OrderBy(x => x.CreatedAt)
                .Take(batch)
                .ToList();

            // Claim them: a concurrent dispatcher will skip these (SKIP LOCKED).
            foreach (var m in claimed) _inFlight.Add(m.Id);
        }

        var delivered = 0;
        foreach (var message in claimed)
        {
            bool ok;
            try
            {
                ok = await dispatch(message);
            }
            catch
            {
                ok = false;
            }

            lock (_gate)
            {
                if (ok)
                {
                    message.DeliveredAt = DateTime.UtcNow; // marked ONLY after success
                    DeliveredMarked.Add(message.Id);
                    delivered++;
                }
                _inFlight.Remove(message.Id); // release the claim (commit)
            }
        }

        return delivered;
    }
}

/// <summary>Test-controlled publisher: success/failure is configurable.</summary>
public sealed class ConfigurablePublisher : ITaskEventPublisher
{
    private readonly object _lock = new();
    public List<TaskChangedEvent> Published { get; } = new();
    public bool ShouldFail { get; set; }

    public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        if (ShouldFail) throw new InvalidOperationException("RabbitMQ unavailable");
        lock (_lock) { Published.Add(evt); }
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

    internal static OutboxMessage MakeMessage(TaskChangedEvent evt, TimeSpan? age = null) => new()
    {
        Id = Guid.NewGuid(),
        EventType = evt.EventType,
        Payload = System.Text.Json.JsonSerializer.Serialize(evt),
        CreatedAt = DateTime.UtcNow - (age ?? TimeSpan.Zero)
    };

    [Fact]
    public async Task DispatchOnce_Publishes_ThenMarksDelivered()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher();
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        var evt = new TaskChangedEvent(Guid.NewGuid(), "Created", "Title", UserTaskStatus.New, DateTime.UtcNow);
        repo.Messages.Add(MakeMessage(evt));

        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        Assert.Single(publisher.Published);
        Assert.Equal("Created", publisher.Published[0].EventType);
        // delivered ONLY after the publish succeeded
        Assert.NotNull(repo.Messages[0].DeliveredAt);
        Assert.Contains(repo.Messages[0].Id, repo.DeliveredMarked);
    }

    [Fact]
    public async Task DispatchOnce_PublishFailure_LeavesMessagePending()
    {
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher { ShouldFail = true };
        var (dispatcher, _, _) = CreateDispatcher(repo, publisher);

        var evt = new TaskChangedEvent(Guid.NewGuid(), "Updated", "Title", UserTaskStatus.InProgress, DateTime.UtcNow);
        var message = MakeMessage(evt);
        repo.Messages.Add(message);

        await RunOneCycleAsync(dispatcher, CancellationToken.None);

        Assert.Empty(publisher.Published);
        // the message stays pending (never marked delivered) so the next cycle retries it
        Assert.DoesNotContain(message.Id, repo.DeliveredMarked);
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
        repo.Messages.Add(MakeMessage(goodEvt, TimeSpan.FromMinutes(1)));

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
