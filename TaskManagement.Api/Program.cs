using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Http.Resilience;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using TaskManagement.Application;
using TaskManagement.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// --- Database and migrations ---
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));

builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("postgres");

// --- Application layers ---
builder.Services.AddScoped<ITaskRepository, EfTaskRepository>();
builder.Services.AddScoped<IOutboxRepository, EfOutboxRepository>();
builder.Services.AddScoped<ITaskService, TaskService>();

// --- Event delivery infrastructure ---
builder.Services.AddSingleton<ITaskEventPublisher, RabbitMqPublisher>();

// Persistent redelivery of events from the outbox
builder.Services.AddHostedService<OutboxDispatcher>();

// Sync client with retry on transient listener failures
builder.Services.AddHttpClient<ISyncEventClient, SyncEventClient>((sp, client) =>
{
    client.BaseAddress = new Uri(
        sp.GetRequiredService<IConfiguration>()["EventListener:BaseUrl"] ?? "http://localhost:8081");
    client.Timeout = TimeSpan.FromSeconds(10);
})
.AddStandardResilienceHandler();

// --- Web ---
builder.Services.AddControllers();

// --- Observability ---
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing =>
    {
        tracing
            .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("TaskManagement.Api"))
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddConsoleExporter();
    });

var app = builder.Build();

// Apply migrations at startup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
}

// Centralized unhandled exception handling (ProblemDetails)
app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        context.Response.ContentType = "application/problem+json";
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("GlobalExceptionHandler");

        var feature = context.Features.Get<IExceptionHandlerPathFeature>();
        logger.LogError(feature?.Error, "Unhandled exception on {Path}", feature?.Path);

        if (app.Environment.IsDevelopment())
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                type = "https://datatracker.ietf.org/doc/html/rfc7231#section-6.6.1",
                title = "Internal server error",
                status = 500,
                detail = feature?.Error?.Message
            });
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                type = "https://datatracker.ietf.org/doc/html/rfc7231#section-6.6.1",
                title = "Internal server error",
                status = 500
            });
        }
    });
});

app.MapControllers();
app.MapHealthChecks("/health");

// Graceful shutdown: let background best-effort sync notifications finish
// so that sending is not cut off midway.
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() =>
{
    using var scope = app.Services.CreateScope();
    var taskService = scope.ServiceProvider.GetRequiredService<ITaskService>();
    taskService.WaitForPendingNotificationsAsync(
        lifetime.ApplicationStopping).GetAwaiter().GetResult();
});

app.Run();