using System.Net.Http.Json;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

/// <summary>
/// HTTP client for the synchronous read edge of the listener service:
/// requests a task's event history and waits for the response.
/// Retry on transient failures is configured in DI (StandardResilienceHandler).
/// Transport failures are translated into <see cref="ListenerUnavailableException"/>
/// so business logic and the API do not depend on HTTP types.
/// </summary>
public sealed class ListenerEventClient : ITaskEventQueryClient
{
    private readonly HttpClient _httpClient;

    public ListenerEventClient(HttpClient httpClient) => _httpClient = httpClient;

    /// <inheritdoc />
    public async Task<IReadOnlyList<TaskChangedEvent>> GetHistoryAsync(
        Guid taskId, CancellationToken ct = default)
    {
        try
        {
            var response = await _httpClient.GetAsync($"api/task-events/{taskId}", ct);
            response.EnsureSuccessStatusCode();

            var events = await response.Content.ReadFromJsonAsync<List<TaskChangedEvent>>(ct);
            return events ?? new List<TaskChangedEvent>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                   && !ct.IsCancellationRequested)
        {
            throw new ListenerUnavailableException(
                $"The listener service did not answer the history request for task {taskId}", ex);
        }
    }
}
