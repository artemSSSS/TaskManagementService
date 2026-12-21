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
/// Tests that failures are logged correctly: a failed publish of the asynchronous
/// event (RabbitMQ) must produce an error and mention the outbox retry, while a
/// successful operation logs no errors.
/// </summary>
public sealed class TaskServiceLoggingTests
{
    private static TaskService CreateService(
        FakeRepository repository,
        ITaskEventPublisher publisher,
        ITaskEventQueryClient historyClient,
        CapturingLogger<TaskService> logger) =>
        new(repository, publisher, historyClient, logger);

    [Fact]
    public async Task PublishFailure_LogsError_MentioningOutboxRetry()
    {
        var repository = new FakeRepository();
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(
            repository, new FailingPublisher(), new FakeHistoryClient(), logger);

        await service.CreateAsync("T", null, CancellationToken.None);

        Assert.Contains(logger.Records,
            r => r.Level == LogLevel.Error && r.Message.Contains("outbox", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SuccessfulOperation_LogsNoErrors()
    {
        var repository = new FakeRepository();
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(
            repository, new FakePublisher(), new FakeHistoryClient(), logger);

        await service.CreateAsync("T", null, CancellationToken.None);

        Assert.DoesNotContain(logger.Records, r => r.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task FailedHistoryRead_IsNotSwallowed_AndLogsNothingMisleading()
    {
        // GetHistoryAsync is a synchronous call: a failure must propagate to the caller
        // (the API answers 503). The service must not log it as a successful operation.
        var logger = new CapturingLogger<TaskService>();
        var service = CreateService(
            new FakeRepository(), new FakePublisher(), new FailingHistoryClient(), logger);

        await Assert.ThrowsAsync<ListenerUnavailableException>(
            () => service.GetHistoryAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.DoesNotContain(logger.Records, r => r.Level >= LogLevel.Error);
    }

    private sealed class FailingPublisher : ITaskEventPublisher
    {
        public Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default) =>
            throw new InvalidOperationException("broker down");
    }

    private sealed class FailingHistoryClient : ITaskEventQueryClient
    {
        public Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(
            Guid taskId, CancellationToken ct = default) =>
            throw new ListenerUnavailableException("listener down");
    }
}