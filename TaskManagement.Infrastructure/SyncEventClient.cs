using System.Net.Http.Json;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

public sealed class SyncEventClient : ISyncEventClient
{
    private readonly HttpClient _httpClient;

    public SyncEventClient(HttpClient httpClient) => _httpClient = httpClient;

    public async Task NotifyAsync(TaskChangedEvent evt, CancellationToken ct = default)
    {
        var response = await _httpClient.PostAsJsonAsync("api/task-events", evt, ct);
        response.EnsureSuccessStatusCode();
    }
}
