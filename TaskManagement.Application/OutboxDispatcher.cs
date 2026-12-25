using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TaskManagement.Domain;

namespace TaskManagement.Application;

/// <summary>
/// Guaranteed delivery of events from the outbox: a periodic background service
/// that is the <b>only</b> publisher of task change events. On each cycle it claims
/// a batch of pending messages and publishes them with publisher confirms, marking a
/// message delivered only after the broker accepted it. Because claiming replaces the
/// old "mark before publish" step, a message is never recorded as delivered before it
/// actually is - the outbox stays the single source of truth.
/// </summary>
public sealed class OutboxDispatcher : BackgroundService
{
    private const int BatchSize = 50;
    private static readonly TimeSpan PollingInterval = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutboxDispatcher> _logger;

    public OutboxDispatcher(IServiceScopeFactory scopeFactory, ILogger<OutboxDispatcher> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollingInterval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await DispatchOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outbox dispatch cycle failed");
            }
        }
    }

    private async Task DispatchOnceAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxRepository>();
        var publisher = scope.ServiceProvider.GetRequiredService<ITaskEventPublisher>();

        // The repository claims the batch (FOR UPDATE SKIP LOCKED) and holds the row
        // locks for the whole claim -> publish -> mark step, so parallel dispatchers
        // never process the same message and a message is marked delivered only once
        // the publish has actually succeeded.
        await outbox.DispatchPendingAsync(BatchSize, async message =>
        {
            var evt = System.Text.Json.JsonSerializer.Deserialize<TaskChangedEvent>(message.Payload);
            if (evt is null)
            {
                _logger.LogWarning("Outbox message {Id} has invalid payload, skipping", message.Id);
                return false; // cannot ever succeed: leave it pending (visible for repair)
            }

            try
            {
                await publisher.PublishAsync(evt, ct);
                return true; // published -> the repository marks it delivered
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to dispatch outbox message {Id}, will retry", message.Id);
                return false; // leave it pending for the next cycle
            }
        }, ct);
    }
}
