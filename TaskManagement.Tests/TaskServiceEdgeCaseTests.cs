using Microsoft.Extensions.Logging.Abstractions;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>
/// Edge cases and wrong-input behavior for <see cref="TaskService"/>:
/// boundaries, invalid transitions, concurrency and failure injection.
/// </summary>
public sealed class TaskServiceEdgeCaseTests
{
    private static TaskService CreateService(
        FakeRepository repository,
        ITaskEventPublisher publisher,
        ITaskEventQueryClient historyClient) =>
        new(repository, publisher, historyClient, NullLogger<TaskService>.Instance);

    private static (TaskService service, FakeRepository repo, FakePublisher publisher, FakeHistoryClient history)
        CreateAll()
    {
        var repo = new FakeRepository();
        var publisher = new FakePublisher();
        var historyClient = new FakeHistoryClient();
        return (CreateService(repo, publisher, historyClient), repo, publisher, historyClient);
    }

    // ---------- boundary values ----------

    [Theory]
    [InlineData("")]                       // empty
    [InlineData("   ")]                    // whitespace only — should NOT be treated as valid by the API layer,
                                           // but the service itself does no validation: document current behavior
    public async Task Create_DoesNotValidate_TitleIsPassedThrough(string title)
    {
        // NOTE: validation is an API-contract concern (data annotations).
        // The service stores whatever it is given; the API layer rejects invalid titles with 400.
        var (service, repo, _, _) = CreateAll();

        var task = await service.CreateAsync(title, null, CancellationToken.None);

        Assert.Equal(title, task.Title);
        Assert.Single(repo.Items);
    }

    [Fact]
    public async Task Create_ExactMaxLengthTitle_IsStoredIntact()
    {
        var (service, repo, _, _) = CreateAll();
        var title = new string('x', 200); // exact boundary

        var task = await service.CreateAsync(title, null, CancellationToken.None);

        Assert.Equal(200, task.Title.Length);
        Assert.Single(repo.Items);
    }

    [Fact]
    public async Task Create_UnicodeAndEmoji_TitleIsPreserved()
    {
        var (service, _, publisher, _) = CreateAll();
        var title = "Задача 🚀 ünicode 中文";

        var task = await service.CreateAsync(title, null, CancellationToken.None);

        Assert.Equal(title, task.Title);
        Assert.Equal(title, publisher.Events.Single().Title);
    }

    [Fact]
    public async Task Update_AllFieldsNull_ChangesNothingExceptTimestamp()
    {
        var (service, _, publisher, _) = CreateAll();
        var task = await service.CreateAsync("Keep me", "original", CancellationToken.None);
        var updatedAtBefore = task.UpdatedAt;
        publisher.Events.Clear();

        var result = await service.UpdateAsync(task.Id, null, null, null, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Keep me", result!.Title);
        Assert.Equal("original", result.Description);
        Assert.Equal(UserTaskStatus.New, result.Status);
        Assert.True(result.UpdatedAt >= updatedAtBefore);
        // an update event is still emitted even for a no-op update
        Assert.Equal("Updated", publisher.Events.Single().EventType);
    }

    [Fact]
    public async Task Update_StatusToEveryEnumValue_IsAccepted()
    {
        var (service, _, _, _) = CreateAll();

        foreach (var status in Enum.GetValues<UserTaskStatus>())
        {
            var task = await service.CreateAsync("T", null, CancellationToken.None);

            var updated = await service.UpdateAsync(task.Id, null, null, status, CancellationToken.None);

            Assert.NotNull(updated);
            Assert.Equal(status, updated!.Status);
        }
    }

    [Fact]
    public async Task Update_SameStatusTwice_IsIdempotentAndStillEvents()
    {
        var (service, _, publisher, _) = CreateAll();
        var task = await service.CreateAsync("T", null, CancellationToken.None);

        await service.UpdateAsync(task.Id, null, null, UserTaskStatus.InProgress, CancellationToken.None);
        await service.UpdateAsync(task.Id, null, null, UserTaskStatus.InProgress, CancellationToken.None);

        // every update produces an event: subscribers may rely on the stream, not just the final state
        Assert.Equal(2, publisher.Events.Count(e => e.EventType == "Updated"));
    }

    [Fact]
    public async Task Update_ToDone_ThenBackToInProgress_IsAllowed()
    {
        // no state machine: any transition is legal (documented behavior)
        var (service, _, _, _) = CreateAll();
        var task = await service.CreateAsync("T", null, CancellationToken.None);

        await service.UpdateAsync(task.Id, null, null, UserTaskStatus.Done, CancellationToken.None);
        var reverted = await service.UpdateAsync(task.Id, null, null, UserTaskStatus.InProgress, CancellationToken.None);

        Assert.Equal(UserTaskStatus.InProgress, reverted!.Status);
    }

    // ---------- event semantics ----------

    [Fact]
    public async Task EventPayload_MatchesTaskState_AtCommitTime()
    {
        var (service, _, publisher, _) = CreateAll();
        var task = await service.CreateAsync("Event title", null, CancellationToken.None);

        await service.UpdateAsync(task.Id, "New title", null, UserTaskStatus.Done, CancellationToken.None);

        var updated = publisher.Events.Single(e => e.EventType == "Updated");
        Assert.Equal(task.Id, updated.TaskId);
        Assert.Equal("New title", updated.Title);
        Assert.Equal(UserTaskStatus.Done, updated.Status);
    }

    [Fact]
    public async Task Delete_PreservesTaskTitleAndId_InDeletedEvent()
    {
        var (service, _, publisher, _) = CreateAll();
        var task = await service.CreateAsync("Doomed", null, CancellationToken.None);
        publisher.Events.Clear();

        await service.DeleteAsync(task.Id, CancellationToken.None);

        var evt = publisher.Events.Single();
        Assert.Equal("Deleted", evt.EventType);
        Assert.Equal(task.Id, evt.TaskId);
        Assert.Equal("Doomed", evt.Title);
        // the status of the deleted task is its last known status
        Assert.Equal(UserTaskStatus.New, evt.Status);
    }

    [Fact]
    public async Task Create_GeneratesUniqueIds_ForConcurrentCalls()
    {
        var (service, _, _, _) = CreateAll();

        var tasks = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => service.CreateAsync("parallel", null, CancellationToken.None)));

        Assert.Equal(50, tasks.Select(t => t.Id).Distinct().Count());
    }

    [Fact]
    public async Task OccurredAt_IsUtcAndNotInTheFuture()
    {
        var (service, _, publisher, _) = CreateAll();

        var before = DateTime.UtcNow.AddSeconds(-1);
        await service.CreateAsync("T", null, CancellationToken.None);
        var after = DateTime.UtcNow.AddSeconds(1);

        var occurredAt = publisher.Events.Single().OccurredAt;
        Assert.InRange(occurredAt, before, after);
    }

    // ---------- repository failures ----------

    [Fact]
    public async Task SaveChangesFailure_OnCreate_PropagatesToCaller()
    {
        var repo = new ThrowingSaveRepository();
        var service = CreateService(repo, new FakePublisher(), new FakeHistoryClient());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateAsync("T", null, CancellationToken.None));
    }

    [Fact]
    public async Task GetPage_WhenRepositoryEmpty_ReturnsEmptyPage_NotNull()
    {
        var (service, _, _, _) = CreateAll();

        var result = await service.GetPageAsync(0, ITaskService.DefaultPageSize, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Empty(result.Items);
        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task GetById_GuidEmpty_ReturnsNull()
    {
        var (service, _, _, _) = CreateAll();

        var result = await service.GetByIdAsync(Guid.Empty, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task Delete_Twice_SecondReturnsFalse()
    {
        var (service, _, publisher, _) = CreateAll();
        var task = await service.CreateAsync("T", null, CancellationToken.None);

        Assert.True(await service.DeleteAsync(task.Id, CancellationToken.None));
        Assert.False(await service.DeleteAsync(task.Id, CancellationToken.None));

        // exactly one "Deleted" event, not two
        Assert.Single(publisher.Events.Where(e => e.EventType == "Deleted"));
    }

    [Fact]
    public async Task Update_ThenGetById_ReturnsSameState()
    {
        var (service, _, _, _) = CreateAll();
        var task = await service.CreateAsync("T", null, CancellationToken.None);

        await service.UpdateAsync(
            task.Id, "after update", "desc", UserTaskStatus.Done, CancellationToken.None);
        var fetched = await service.GetByIdAsync(task.Id, CancellationToken.None);

        Assert.NotNull(fetched);
        Assert.Equal("after update", fetched!.Title);
        Assert.Equal("desc", fetched.Description);
        Assert.Equal(UserTaskStatus.Done, fetched.Status);
    }

    // ---------- cancellation ----------

    [Fact]
    public async Task Create_WithAlreadyCancelledToken_DoesNotCorruptState()
    {
        // NOTE: the in-memory fake does not observe cancellation, so the actual
        // EF Core repositories throw OperationCanceledException here. What the
        // service must guarantee regardless: a cancelled call never leaves
        // half-written state in the repository.
        var (service, repo, _, _) = CreateAll();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            await service.CreateAsync("T", null, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // acceptable: cancellation propagated
        }

        // whichever happened, Items and Outbox stay consistent (0 or 1 of each)
        var items = repo.Items.Count;
        var outbox = repo.Outbox.Count;
        Assert.True(items == outbox, $"Inconsistent state: {items} items vs {outbox} outbox messages");
    }

    // ---------- synchronous history read ----------

    [Fact]
    public async Task GetHistory_WhenListenerReturnsEmpty_ReturnsEmptyList()
    {
        var (service, _, _, _) = CreateAll();

        var history = await service.GetHistoryAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.NotNull(history);
        Assert.Empty(history);
    }

    [Fact]
    public async Task GetHistory_PropagatesListenerFailure()
    {
        // the synchronous read must surface the failure (the API maps it to 503)
        // rather than silently returning an empty history
        var service = new TaskService(
            new FakeRepository(), new FakePublisher(), new FailingHistoryClient(),
            NullLogger<TaskService>.Instance);

        await Assert.ThrowsAsync<ListenerUnavailableException>(
            () => service.GetHistoryAsync(Guid.NewGuid(), CancellationToken.None));
    }

    // ---------- fakes used only here ----------

    /// <summary>Repository whose SaveChangesAsync always fails (simulating a dead DB).</summary>
    private sealed class ThrowingSaveRepository : FakeRepository
    {
        public override Task SaveChangesAsync(CancellationToken ct) =>
            throw new InvalidOperationException("Database unavailable");
    }

    /// <summary>History client whose synchronous call always fails (listener unreachable).</summary>
    private sealed class FailingHistoryClient : ITaskEventQueryClient
    {
        public Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(
            Guid taskId, CancellationToken ct = default) =>
            throw new ListenerUnavailableException("listener down");
    }
}
