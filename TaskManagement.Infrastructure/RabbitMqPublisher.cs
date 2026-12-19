using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

/// <summary>
/// Надёжный publisher событий в RabbitMQ:
/// ленивое переподключение после обрыва, publisher confirms, асинхронный API.
/// </summary>
public sealed class RabbitMqPublisher : ITaskEventPublisher, IDisposable
{
    internal const string QueueName = "task-events";

    private readonly ConnectionFactory _factory;
    private readonly ILogger<RabbitMqPublisher> _logger;
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    private IConnection? _connection;
    private IModel? _channel;

    public RabbitMqPublisher(IConfiguration configuration, ILogger<RabbitMqPublisher> logger)
    {
        _logger = logger;
        _factory = new ConnectionFactory
        {
            HostName = configuration["RabbitMq:Host"] ?? "localhost",
            UserName = configuration["RabbitMq:User"] ?? "guest",
            Password = configuration["RabbitMq:Password"] ?? "guest",
            DispatchConsumersAsync = true,
            RequestedHeartbeat = TimeSpan.FromSeconds(30)
        };
    }

        /// <summary>Публикует событие с подтверждением доставки брокером (publisher confirms).</summary>
    public async Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        await _publishLock.WaitAsync(ct);
        try
        {
            var channel = EnsureChannel();
            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(evt));
            var props = channel.CreateBasicProperties();
            props.Persistent = true;
            props.MessageId = evt.TaskId.ToString();
            props.Type = evt.EventType;

            channel.BasicPublish(
                exchange: string.Empty,
                routingKey: QueueName,
                basicProperties: props,
                body: body);

            // Ожидаем подтверждение от брокера с таймаутом; при отказе — исключение
            if (!channel.WaitForConfirms(TimeSpan.FromSeconds(10)))
            {
                throw new InvalidOperationException(
                    $"RabbitMQ did not confirm publish of event {evt.TaskId} within timeout");
            }
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>Создаёт соединение и канал при первом использовании либо после обрыва.</summary>
    private IModel EnsureChannel()
    {
        if (_channel is { IsOpen: true }) return _channel;

        DisposeChannel();

        _connection?.Dispose();
        _connection = _factory.CreateConnection();
                _connection.ConnectionShutdown += (_, args) =>
                    _logger.LogWarning("RabbitMQ connection shutdown: {Cause}", args.Cause);

        _channel = _connection.CreateModel();
        _channel.ConfirmSelect();
        _channel.QueueDeclare(
            queue: QueueName,
            durable: true,
            exclusive: false,
            autoDelete: false);

        _logger.LogInformation("Connected to RabbitMQ, queue '{Queue}' declared", QueueName);
        return _channel;
    }

    private void DisposeChannel()
    {
        try { _channel?.Dispose(); } catch (ObjectDisposedException) { }
        _channel = null;
    }

    public void Dispose()
    {
        DisposeChannel();
        _connection?.Dispose();
        _publishLock.Dispose();
    }
}
