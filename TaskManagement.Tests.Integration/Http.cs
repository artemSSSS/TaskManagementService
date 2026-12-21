using System.Net;
using System.Text;
using System.Text.Json;

namespace TaskManagement.IntegrationTests;

/// <summary>Status returned when the request fails at the transport level (service unreachable).</summary>
internal static class UnreachableStatus
{
    public const HttpStatusCode Value = 0;
}

/// <summary>HTTP helpers shared by integration tests.</summary>
internal static class Http
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>POSTs JSON and deserializes the created task.</summary>
    public static async Task<TaskDto> CreateTaskAsync(
        HttpClient client, string title, string? description = null)
    {
        var body = description is null
            ? JsonSerializer.Serialize(new { title })
            : JsonSerializer.Serialize(new { title, description });

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/tasks", content);
        response.EnsureSuccessStatusCode();
        return Deserialize<TaskDto>(response);
    }

    /// <summary>PUTs a partial update and returns the updated task.</summary>
    public static async Task<TaskDto> UpdateTaskAsync(HttpClient client, Guid id, string jsonBody)
    {
        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        var response = await client.PutAsync($"/api/tasks/{id}", content);
        response.EnsureSuccessStatusCode();
        return Deserialize<TaskDto>(response);
    }

    /// <summary>
    /// PUTs a partial update and only reports the status code (never throws on 4xx),
    /// used by tests that assert on the status of a concurrent outcome.
    /// </summary>
    public static async Task<HttpStatusCode> UpdateStatusAsync(HttpClient client, Guid id, string jsonBody)
    {
        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        try
        {
            var response = await client.PutAsync($"/api/tasks/{id}", content);
            return response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return UnreachableStatus.Value;
        }
    }

    /// <summary>
    /// DELETEs a path and only reports the status code (never throws on 4xx).
    /// </summary>
    public static async Task<HttpStatusCode> DeleteStatusAsync(HttpClient client, string path)
    {
        try
        {
            var response = await client.DeleteAsync(path);
            return response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return UnreachableStatus.Value;
        }
    }

    /// <summary>GETs one page of tasks and deserializes the paged response.</summary>
    public static async Task<PagedTasksDto> GetPageAsync(HttpClient api, int? offset = null, int? limit = null)
    {
        var query = new List<string>();
        if (offset is not null) query.Add($"offset={offset}");
        if (limit is not null) query.Add($"limit={limit}");
        var path = query.Count == 0 ? "/api/tasks" : "/api/tasks?" + string.Join('&', query);

        var response = await api.GetAsync(path);
        response.EnsureSuccessStatusCode();
        return Deserialize<PagedTasksDto>(response);
    }

    /// <summary>GETs all events stored by the listener.</summary>
    public static async Task<List<EventDto>> GetListenerEventsAsync(HttpClient listener)
    {
        var response = await listener.GetAsync("/api/task-events");
        response.EnsureSuccessStatusCode();
        return Deserialize<List<EventDto>>(response);
    }

    /// <summary>GETs the event history of a task through the API's synchronous proxy endpoint.</summary>
    public static async Task<List<EventDto>> GetTaskHistoryAsync(HttpClient api, Guid taskId)
    {
        var response = await api.GetAsync($"/api/tasks/{taskId}/events");
        response.EnsureSuccessStatusCode();
        return Deserialize<List<EventDto>>(response);
    }

    /// <summary>GETs the history endpoint and reports only the status code (never throws on 4xx/5xx).</summary>
    public static Task<HttpStatusCode> GetTaskHistoryStatusAsync(HttpClient api, Guid taskId) =>
        GetStatusAsync(api, $"/api/tasks/{taskId}/events");

    /// <summary>GETs a path without throwing on non-2xx; returns 0 if the service is unreachable.</summary>
    public static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string path)
    {
        try
        {
            var response = await client.GetAsync(path);
            return response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return UnreachableStatus.Value;
        }
    }

    private static T Deserialize<T>(HttpResponseMessage response)
    {
        var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return JsonSerializer.Deserialize<T>(json, JsonOptions)!;
    }
}