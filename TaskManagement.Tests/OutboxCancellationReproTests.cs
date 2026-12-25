using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Regression test for the original outbox-cancellation bug, re-expressed against the
/// Variant-2 design (dispatcher-only publishing).
///
/// <para>Under the old design TaskService marked the row <c>DeliveredAt</c> and published
/// inline; when the client aborted mid-publish, the compensating write ran on the already
/// cancelled request token, was rolled back, and the row stayed "delivered" forever -
/// invisible to the dispatcher, so the event was lost.</para>
///
/// <para>Under Variant 2 there is no inline publish and no compensating write: the request
/// only records a <b>pending</b> row. A cancelled request therefore cannot leave a row in a
/// half-delivered state; the dispatcher always sees it via <c>WHERE DeliveredAt IS NULL</c>
/// and delivers it. These tests pin that invariant.</para>
/// </summary>
public sealed class OutboxCancellationReproTests
{
    [Fact]
    public async Task CancelledRequest_NeverLeavesARowMarkedDelivered()
    {
        // Worst case from the old bug: the database already accepted the write when the
        // request token was cancelled. There is nothing to compensate for, because under
        // Variant 2 the request never sets DeliveredAt and never touches the broker - the
        // committed row is pending exactly as written.
        var repo = new EfLikeRepository { ObserveCancellation = false };
        var service = new TaskService(repo, new FakeHistoryClient(), NullLogger<TaskService>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // the client has already gone away

        await service.CreateAsync("Cancel23", null, cts.Token);

        Assert.Single(repo.Outbox);
        Assert.Null(repo.Outbox[0].DeliveredAt);
    }

    [Fact]
    public async Task CancelledBeforeCommit_WritesNothing_AndNeverADeliveredRow()
    {
        // The other timing: the token is cancelled before the commit runs. Nothing is
        // persisted at all, which is safe - in particular no "delivered" row is left
        // behind (the failure mode of the original bug).
        var repo = new EfLikeRepository { ObserveCancellation = true };
        var service = new TaskService(repo, new FakeHistoryClient(), NullLogger<TaskService>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.CreateAsync("Cancel23", null, cts.Token));

        Assert.Empty(repo.Outbox);
    }

    [Fact]
    public async Task PendingRow_IsPickedUpAndDeliveredByTheDispatcher()
    {
        // End-to-end within the unit boundary: a write leaves a pending row, a dispatcher
        // cycle publishes it and marks it delivered. If the first publish fails, the row
        // stays pending and the next cycle retries - the event is never lost.
        var repo = new FakeOutboxRepository();
        var publisher = new ConfigurablePublisher { ShouldFail = true };
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxRepository>(repo);
        services.AddSingleton<ITaskEventPublisher>(publisher);
        var provider = services.BuildServiceProvider();
        var dispatcher = new OutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OutboxDispatcher>.Instance);

        // the write request records a pending row (broker not touched)
        var evt = new TaskChangedEvent(Guid.NewGuid(), "Created", "Cancel23", UserTaskStatus.New, DateTime.UtcNow);
        repo.Messages.Add(OutboxDispatcherTests.MakeMessage(evt));

        // cycle 1: broker down -> still pending
        await RunOneCycleAsync(dispatcher);
        Assert.Null(repo.Messages[0].DeliveredAt);

        // cycle 2: broker recovered -> delivered
        publisher.ShouldFail = false;
        await RunOneCycleAsync(dispatcher);
        Assert.NotNull(repo.Messages[0].DeliveredAt);
        Assert.Single(publisher.Published);
    }

    private static Task RunOneCycleAsync(OutboxDispatcher dispatcher)
    {
        var method = typeof(OutboxDispatcher).GetMethod(
            "DispatchOnceAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (Task)method.Invoke(dispatcher, new object[] { CancellationToken.None })!;
    }

    /// <summary>
    /// Repository that mimics EF Core: SaveChangesAsync throws when the token is
    /// already cancelled, and only a successful save copies the tracked rows into
    /// the "database".
    /// </summary>
    private sealed class EfLikeRepository : ITaskRepository
    {
        private readonly List<OutboxMessage> _trackedOutbox = new();

        public List<TaskItem> Items { get; } = new();

        /// <summary>
        /// When true, mimics EF Core throwing on an already-cancelled token; when false,
        /// mimics a save that had already completed (the write wins even though the
        /// client has aborted). Both timings must never leave a "delivered" row behind.
        /// </summary>
        public bool ObserveCancellation { get; set; } = true;

        /// <summary>Committed rows as they would exist in the database.</summary>
        public List<OutboxMessage> Outbox { get; } = new();

        public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Items.FirstOrDefault(x => x.Id == id));

        public Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct) =>
            Task.FromResult(new PagedResult<TaskItem>(Items.Skip(offset).Take(limit).ToList(), Items.Count));

        public Task AddAsync(TaskItem task, CancellationToken ct)
        {
            Items.Add(task);
            return Task.CompletedTask;
        }

        public void Delete(TaskItem task) => Items.Remove(task);

        public void AddOutboxMessage(OutboxMessage message) => _trackedOutbox.Add(message);

        public Task SaveChangesAsync(CancellationToken ct)
        {
            // EF Core throws if the token is cancelled before the command runs.
            if (ObserveCancellation)
            {
                ct.ThrowIfCancellationRequested();
            }

            // "Commit": snapshot the tracked rows into the database. Note the row's
            // DeliveredAt is exactly as the service left it - null.
            Outbox.Clear();
            foreach (var m in _trackedOutbox)
            {
                Outbox.Add(new OutboxMessage
                {
                    Id = m.Id,
                    Payload = m.Payload,
                    EventType = m.EventType,
                    CreatedAt = m.CreatedAt,
                    DeliveredAt = m.DeliveredAt
                });
            }
            return Task.CompletedTask;
        }
    }
}
