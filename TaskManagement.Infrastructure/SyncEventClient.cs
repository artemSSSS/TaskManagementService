using System.Net.Http.Json;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

/// <summary>
/// HTTP-клиент синхронного уведомления сервиса-слушателя о событиях задач.
/// Retry на временные сбои настраивается в DI (StandardResilienceHandler).
/// </summary>
public sealed class SyncEventClient : ISyncEventClient
{
    private readonly HttpClient _httpClient;

    public SyncEventClient(HttpClient httpClient) => _httpClient = httpClient;

    /// <inheritdoc />
    public async Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        var response = await _httpClient.PostAsJsonAsync("api/task-events", evt, ct);
        response.EnsureSuccessStatusCode();
    }
}
