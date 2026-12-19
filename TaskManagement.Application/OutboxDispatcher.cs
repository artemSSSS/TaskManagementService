using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TaskManagement.Domain;

namespace TaskManagement.Application;

/// <summary>
/// Гарантированная доставка событий из outbox: периодический фоновый сервис,
/// который отправляет в RabbitMQ все недоставленные сообщения и помечает их доставленными.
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

        // Атомарная выдача (SKIP LOCKED): сообщение уже помечено в обработке,
        // параллельный диспетчер его не получит.
        var pending = await outbox.DequeueUndeliveredAsync(BatchSize, ct);
        if (pending.Count == 0) return;

        foreach (var message in pending)
        {
            try
            {
                var evt = System.Text.Json.JsonSerializer.Deserialize<TaskChangedEvent>(message.Payload);
                if (evt is null)
                {
                    _logger.LogWarning("Outbox message {Id} has invalid payload, skipping", message.Id);
                    continue;
                }

                await publisher.PublishAsync(evt, ct);
            }
            catch (Exception ex)
            {
                // Возвращаем в очередь для повторной попытки на следующем цикле
                _logger.LogWarning(ex,
                    "Failed to dispatch outbox message {Id}, will retry", message.Id);
                await outbox.MarkUndeliveredAsync(new[] { message.Id }, ct);
            }
        }
    }
}