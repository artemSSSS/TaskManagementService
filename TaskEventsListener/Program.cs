using TaskEventsListener;
using TaskManagement.Domain;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<EventStore>();
builder.Services.AddHostedService<RabbitMqConsumer>();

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

app.Run();
