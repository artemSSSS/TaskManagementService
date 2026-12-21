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

// Read edge (synchronous): the Task Management API calls these endpoints and waits
// for the response. Events themselves arrive only asynchronously via RabbitMQ
// (see RabbitMqConsumer), so there is no write endpoint for events here.
app.MapGet("/api/task-events", (EventStore store) => Results.Ok(store.GetAll()));

app.MapGet("/api/task-events/{taskId:guid}", (Guid taskId, EventStore store) =>
    Results.Ok(store.GetByTaskId(taskId)));

app.MapHealthChecks("/health");

app.Run();