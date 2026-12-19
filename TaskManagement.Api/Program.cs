using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Http.Resilience;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using TaskManagement.Application;
using TaskManagement.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// --- БД и миграции ---
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));

builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("postgres");

// --- Слои приложения ---
builder.Services.AddScoped<ITaskRepository, EfTaskRepository>();
builder.Services.AddScoped<IOutboxRepository, EfOutboxRepository>();
builder.Services.AddScoped<ITaskService, TaskService>();

// --- Инфраструктура доставки событий ---
builder.Services.AddSingleton<ITaskEventPublisher, RabbitMqPublisher>();

// Персистентная повторная доставка событий из outbox
builder.Services.AddHostedService<OutboxDispatcher>();

// Синхронный клиент с retry на временные сбои слушателя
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

// Применяем миграции при старте
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
}

// Единая обработка необработанных исключений (ProblemDetails)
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

// Graceful shutdown: даём фоновым best-effort sync-уведомлениям завершиться,
// чтобы не обрывать отправку на середине.
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() =>
{
    using var scope = app.Services.CreateScope();
    var taskService = scope.ServiceProvider.GetRequiredService<ITaskService>();
    taskService.WaitForPendingNotificationsAsync(
        lifetime.ApplicationStopping).GetAwaiter().GetResult();
});

app.Run();