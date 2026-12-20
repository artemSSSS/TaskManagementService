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
/// Tests that failures are logged correctly: a failed publish must produce
/// an error, a failed sync notification a warning (non-critical channel).
/// </summary>
public sealed class TaskServiceLoggingTests
{
    private static TaskService CreateService(
        FakeRepository repository,
        ITaskEventPublisher publisher,
        ISyncEventClient syncClient,
        CapturingLogger<TaskService> logger) =>
        new(repository, publisher, syncClient, logger);

    [Fact]
    public async Task PublishFailure_LogsError_MentioningOutboxRetry()
    {
        var repository = new FakeRepository();
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(
            repository, new FailingPublisher(), new FakeSyncClient(), logger);

        await service.CreateAsync("T", null, CancellationToken.None);

        Assert.Contains(logger.Records,
            r => r.Level == LogLevel.Error && r.Message.Contains("outbox", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SyncFailure_LogsWarning_NotError()
    {
        var repository = new FakeRepository();
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(
            repository, new FakePublisher(), new FailingSyncClient(), logger);

        await service.CreateAsync("T", null, CancellationToken.None);
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        Assert.Contains(logger.Records, r => r.Level == LogLevel.Warning);
        // sync failure must not be logged as error: delivery is guaranteed via RabbitMQ
        Assert.DoesNotContain(logger.Records,
            r => r.Level == LogLevel.Error && r.Message.Contains("Sync listener"));
    }

    [Fact]
    public async Task SuccessfulOperation_LogsNoErrors()
    {
        var repository = new FakeRepository();
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(
            repository, new FakePublisher(), new FakeSyncClient(), logger);

        await service.CreateAsync("T", null, CancellationToken.None);
        await service.WaitForPendingNotificationsAsync(CancellationToken.None);

        Assert.DoesNotContain(logger.Records, r => r.Level >= LogLevel.Error);
    }

    private sealed class FailingPublisher : ITaskEventPublisher
    {
        public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default) =>
            throw new InvalidOperationException("broker down");
    }

    private sealed class FailingSyncClient : ISyncEventClient
    {
        public Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default) =>
            throw new HttpRequestException("listener down");
    }
}