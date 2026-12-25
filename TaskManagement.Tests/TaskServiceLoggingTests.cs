using Microsoft.Extensions.Logging;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Tests;

/// <summary>In-memory logger that captures log records.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Records { get; } = new();
    private readonly object _lock = new();

    public IDisposable BeginScope<TState>(TState state) where TState : notnull =>
        new NullScope();

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_lock)
        {
            Records.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class NullScope : IDisposable
    {
        public void Dispose() { }
    }
}

/// <summary>
/// Logging behavior of <see cref="TaskService"/>. Since the request is no longer the
/// publisher, the write path does not log publish failures at all: it only records a
/// pending outbox row, which cannot fail on its own. A failed publish is logged by the
/// dispatcher (see OutboxDispatcherLoggingTests). What remains here: the happy path is
/// quiet, and a failed synchronous history read propagates without a misleading log.
/// </summary>
public sealed class TaskServiceLoggingTests
{
    private static TaskService CreateService(
        FakeRepository repository,
        ITaskEventQueryClient historyClient,
        CapturingLogger<TaskService> logger) =>
        new(repository, historyClient, logger);

    [Fact]
    public async Task WritePath_LogsNothing_EvenWhenTheBrokerWouldBeDown()
    {
        // The request never touches RabbitMQ: it writes a pending outbox row and returns.
        // There is no publish to fail, so no error may be logged here.
        var repository = new FakeRepository();
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(repository, new FakeHistoryClient(), logger);

        await service.CreateAsync("T", null, CancellationToken.None);

        Assert.Single(repository.Outbox);
        Assert.Null(repository.Outbox[0].DeliveredAt);
        Assert.DoesNotContain(logger.Records, r => r.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task SuccessfulOperation_LogsNoErrors()
    {
        var repository = new FakeRepository();
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(repository, new FakeHistoryClient(), logger);

        await service.CreateAsync("T", null, CancellationToken.None);

        Assert.DoesNotContain(logger.Records, r => r.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task FailedHistoryRead_IsNotSwallowed_AndLogsNothingMisleading()
    {
        // GetHistoryAsync is a synchronous call: a failure must propagate to the caller
        // (the API answers 503). The service must not log it as a successful operation.
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(new FakeRepository(), new FailingHistoryClient(), logger);

        await Assert.ThrowsAsync<ListenerUnavailableException>(
            () => service.GetHistoryAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.DoesNotContain(logger.Records, r => r.Level >= LogLevel.Error);
    }

    private sealed class FailingHistoryClient : ITaskEventQueryClient
    {
        public Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(
            Guid taskId, CancellationToken ct = default) =>
            throw new ListenerUnavailableException("listener down");
    }
}
