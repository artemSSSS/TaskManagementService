using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RabbitMQ.Client;
using TaskEventsListener;
using TaskManagement.Domain;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<EventStore>();
builder.Services.AddHostedService<RabbitMqConsumer>();

builder.Services.AddHealthChecks().AddCheck(
    "rabbitmq",
    () =>
    {
        try
        {
            var factory = new ConnectionFactory
            {
                HostName = builder.Configuration["RabbitMq:Host"] ?? "localhost",
                UserName = builder.Configuration["RabbitMq:User"] ?? "guest",
                Password = builder.Configuration["RabbitMq:Password"] ?? "guest",
                RequestedHeartbeat = TimeSpan.FromSeconds(10)
            };
            using var connection = factory.CreateConnection();
            using var channel = connection.CreateModel();
            channel.QueueDeclarePassive(RabbitMqConsumer.QueueName);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("RabbitMQ is unavailable", ex);
        }
    });

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing =>
    {
        tracing
            .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("TaskEventsListener"))
            .AddAspNetCoreInstrumentation()
            .AddConsoleExporter();
    });

var app = builder.Build();

app.MapPost("/api/task-events", (
    TaskChangedEvent evt,
    EventStore store,
    ILogger<Program> logger) =>
{
    logger.LogInformation(
        "Task event received: {EventType} {TaskId} {Title} {Status}",
        evt.EventType, evt.TaskId, evt.Title, evt.Status);

    store.Add(evt);
    return Results.Accepted();
});

app.MapGet("/api/task-events", (EventStore store) => Results.Ok(store.GetAll()));

app.MapHealthChecks("/health");

app.Run();