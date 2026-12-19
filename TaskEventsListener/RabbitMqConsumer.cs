using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using TaskManagement.Domain;

namespace TaskEventsListener;

public sealed class RabbitMqConsumer : BackgroundService
{
    private const string QueueName = "task-events";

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
            Password = _configuration["RabbitMq:Password"] ?? "guest"
        };

        using var connection = factory.CreateConnection();
        using var channel = connection.CreateModel();

        channel.QueueDeclare(
            queue: QueueName,
            durable: true,
            exclusive: false,
            autoDelete: false);

        var consumer = new EventingBasicConsumer(channel);

        consumer.Received += (_, args) =>
        {
            var json = Encoding.UTF8.GetString(args.Body.ToArray());
            var evt = JsonSerializer.Deserialize<TaskChangedEvent>(json);

            if (evt is null) return;

            _logger.LogInformation(
                "RabbitMQ task event received: {EventType} {TaskId} {Title} {Status}",
                evt.EventType, evt.TaskId, evt.Title, evt.Status);

            _store.Add(evt);
        };

        channel.BasicConsume(
            queue: QueueName,
            autoAck: true,
            consumer: consumer);

        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
