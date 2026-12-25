using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

/// <summary>
/// Reliable RabbitMQ event publisher:
/// lazy reconnect after a disconnect, publisher confirms, async API.
/// </summary>
public sealed class RabbitMqPublisher : ITaskEventPublisher, IDisposable
{
    internal const string QueueName = "task-events";

    /// <summary>
    /// How long a publish may wait for the publisher lock. The outbox dispatcher is the
    /// only caller, so this normally never contends; the bound exists so that one publish
    /// stuck reconnecting to a dead broker cannot block the dispatcher's whole batch
    /// indefinitely - it fails fast and the message is retried on the next cycle.
    /// </summary>
    private static readonly TimeSpan PublishLockWait = TimeSpan.FromMilliseconds(500);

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
            RequestedHeartbeat = TimeSpan.FromSeconds(30),

            // Bound each connect/handshake attempt: without this the client inherits
            // the OS TCP timeout (tens of seconds on some platforms), so a dead broker
            // would stall the dispatcher cycle far too long. Failing fast lets the
            // publish throw quickly and the message stay pending for the next retry;
            // the outbox guarantees eventual delivery regardless.
            RequestedConnectionTimeout = TimeSpan.FromSeconds(1),
            HandshakeContinuationTimeout = TimeSpan.FromSeconds(1),
            // The very first connect happens on the publish thread, so it must not
            // hold the publish lock for long either.
            ContinuationTimeout = TimeSpan.FromSeconds(1)
        };
    }

    /// <summary>Publishes an event with broker delivery confirmation (publisher confirms).</summary>
    public async Task PublishAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        // The outbox dispatcher is the only caller, so the lock rarely contends. It is
        // still bounded so that a publish stuck reconnecting to a dead broker cannot
        // block the rest of the batch: on timeout we throw, the repository leaves the
        // message pending, and the next cycle retries it.
        if (!await _publishLock.WaitAsync(PublishLockWait, ct))
        {
            throw new TimeoutException(
                "RabbitMQ publisher is busy; the outbox dispatcher will retry this message");
        }

        try
        {
            var channel = EnsureChannel();
            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(evt));
            var props = channel.CreateBasicProperties();
            props.Persistent = true;
            // Idempotency key: unique per event (TaskId repeats across a task's events),
            // so an idempotent consumer can deduplicate a redelivery by this id.
            props.MessageId = evt.EventId.ToString();
            props.Type = evt.EventType;

            channel.BasicPublish(
                exchange: string.Empty,
                routingKey: QueueName,
                basicProperties: props,
                body: body);

            // Wait for broker confirmation with a timeout; throw on failure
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

    /// <summary>Creates the connection and channel on first use or after a disconnect.</summary>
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
