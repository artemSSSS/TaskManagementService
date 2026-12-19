using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using TaskManagement.Domain;

namespace TaskEventsListener;

/// <summary>
/// Consumer событий задач из RabbitMQ.
/// Использует manual ack: сообщение подтверждается только после успешной обработки,
/// при ошибке обрабатывания уходит nack с повторной постановкой в очередь.
/// Автоматически переподключается к брокеру после обрыва.
/// </summary>
public sealed class RabbitMqConsumer : BackgroundService
{
    internal const string QueueName = "task-events";
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    private readonly IConfiguration _configuration;
    private readonly EventStore _store;
    private readonly ILogger<RabbitMqConsumer> _logger;

    public RabbitMqConsumer(
        IConfiguration configuration,
        EventStore store,
        ILogger<RabbitMqConsumer> logger)
    {
        _configuration = configuration;
        _store = store;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _configuration["RabbitMq:Host"] ?? "localhost",
            UserName = _configuration["RabbitMq:User"] ?? "guest",
            Password = _configuration["RabbitMq:Password"] ?? "guest",
            DispatchConsumersAsync = true,
            RequestedHeartbeat = TimeSpan.FromSeconds(30)
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IModel? channel = null;

            try
            {
                connection = factory.CreateConnection();
                channel = connection.CreateModel();
                StartConsuming(channel);
                stoppingToken.ThrowIfCancellationRequested();
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // штатная остановка
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "RabbitMQ consumer failed, reconnecting in {Delay}s", ReconnectDelay.TotalSeconds);
                try { await Task.Delay(ReconnectDelay, stoppingToken); }
                catch (OperationCanceledException) { }
            }
            finally
            {
                channel?.Dispose();
                connection?.Dispose();
            }
        }
    }

    private void StartConsuming(IModel channel)
    {
        channel.QueueDeclare(
            queue: QueueName,
            durable: true,
            exclusive: false,
            autoDelete: false);

        var consumer = new AsyncEventingBasicConsumer(channel);

        consumer.Received += async (_, args) =>
        {
            try
            {
                var json = Encoding.UTF8.GetString(args.Body.ToArray());
                var evt = JsonSerializer.Deserialize<TaskChangedEvent>(json);

                if (evt is null)
                {
                    _logger.LogWarning("Discarding malformed event message");
                    channel.BasicAck(args.DeliveryTag, multiple: false);
                    return;
                }

                _logger.LogInformation(
                    "RabbitMQ task event received: {EventType} {TaskId} {Title} {Status}",
                    evt.EventType, evt.TaskId, evt.Title, evt.Status);

                _store.Add(evt);
                channel.BasicAck(args.DeliveryTag, multiple: false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to process message, requeueing");
                channel.BasicNack(args.DeliveryTag, multiple: false, requeue: true);
            }
        };

        channel.BasicConsume(
            queue: QueueName,
            autoAck: false,
            consumer: consumer);

        _logger.LogInformation("Consuming queue '{Queue}'", QueueName);
    }
}