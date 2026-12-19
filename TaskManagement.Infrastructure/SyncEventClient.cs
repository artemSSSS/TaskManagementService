using System.Net.Http.Json;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

/// <summary>
/// HTTP client for synchronously notifying the listener service about task events.
/// Retry on transient failures is configured in DI (StandardResilienceHandler).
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
