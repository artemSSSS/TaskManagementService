using System.Net;
using System.Text;
using System.Text.Json;
using TaskManagement.IntegrationTests.Fixtures;
using Xunit;

namespace TaskManagement.IntegrationTests;

/// <summary>
/// Negative and boundary integration tests for the HTTP API:
/// malformed input, boundary lengths, bad routes, wrong content types.
/// Each test is fully independent (no reliance on other tests' state).
/// </summary>
[Collection("integration")]
public sealed class ValidationTests
{
    private readonly StackFixture _stack;

    public ValidationTests(StackFixture stack) => _stack = stack;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private async Task<HttpResponseMessage> PostRawAsync(string json, string contentType = "application/json")
    {
        using var content = new StringContent(json, Encoding.UTF8, contentType);
        return await _stack.Api.PostAsync("/api/tasks", content);
    }

    private async Task<HttpResponseMessage> PutRawAsync(Guid id, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _stack.Api.PutAsync($"/api/tasks/{id}", content);
    }

    // ---------- create: validation ----------

    [Theory]
    [InlineData("{\"title\":\"\"}")]                          // empty title
    [InlineData("{}")]                                        // title missing
    [InlineData("{\"title\":null}")]                          // explicit null
    [InlineData("{\"description\":\"no title here\"}")]       // title missing, description present
    public async Task Create_InvalidBody_Returns400(string json)
    {
        var response = await PostRawAsync(json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_TitleTooLong_Returns400()
    {
        var title = new string('x', 201); // boundary: 200 is OK, 201 is rejected
        var response = await PostRawAsync(JsonSerializer.Serialize(new { title }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_DescriptionTooLong_Returns400()
    {
        var response = await PostRawAsync(JsonSerializer.Serialize(new
        {
            title = "ok",
            description = new string('y', 2001)
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_MalformedJson_Returns400_Not500()
    {
        var response = await PostRawAsync("{not valid json!!");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_EmptyBody_Returns400()
    {
        using var content = new StringContent("", Encoding.UTF8, "application/json");
        var response = await _stack.Api.PostAsync("/api/tasks", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_WrongContentType_Returns415()
    {
        var response = await PostRawAsync("{\"title\":\"ok\"}", contentType: "text/plain");

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Create_UnknownJsonFields_AreIgnored_NotFatal()
    {
        // forward compatibility: extra fields from future clients must not break the API
        var response = await PostRawAsync(
            "{\"title\":\"ok\",\"FutureField\":{\"nested\":true},\"Another\":123}");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Create_UnicodeAndSpecialChars_RoundTrips()
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new { title = "Задача \U0001f680 \"кавычки\" \\ slash" }),
            Encoding.UTF8, "application/json");
        var response = await _stack.Api.PostAsync("/api/tasks", content);
        response.EnsureSuccessStatusCode();

        var task = JsonSerializer.Deserialize<TaskDto>(
            await response.Content.ReadAsStringAsync(), WebJson)!;

        Assert.Contains("Задача", task.Title);
        Assert.Contains("\U0001f680", task.Title);
    }

    // ---------- update: validation ----------

    [Fact]
    public async Task Update_NonNumericStatus_Returns400()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "status probe");

        var response = await PutRawAsync(task.Id, "{\"status\":\"abc\"}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Update_EmptyTitle_Returns400()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "title probe");

        var response = await PutRawAsync(task.Id, "{\"title\":\"\"}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Update_MalformedJson_Returns400()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "malformed target");

        var response = await PutRawAsync(task.Id, "{broken");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Update_TitleTooLong_Returns400()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "short");

        var response = await PutRawAsync(
            task.Id, JsonSerializer.Serialize(new { title = new string('x', 201) }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Update_EmptyBody_IsNoOp200()
    {
        // partial update with no fields: allowed, nothing changes except UpdatedAt
        var task = await Http.CreateTaskAsync(_stack.Api, "no-op target");

        var response = await PutRawAsync(task.Id, "{}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = JsonSerializer.Deserialize<TaskDto>(
            await response.Content.ReadAsStringAsync(), WebJson)!;
        Assert.Equal("no-op target", updated.Title);
        Assert.Equal(0, updated.Status);
    }

    [Fact]
    public async Task Update_UnknownFields_AreIgnored()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "unknown fields");

        var response = await PutRawAsync(
            task.Id, "{\"status\":2,\"Whatever\":true,\"Nested\":{\"a\":1}}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = JsonSerializer.Deserialize<TaskDto>(
            await response.Content.ReadAsStringAsync(), WebJson)!;
        Assert.Equal(2, updated.Status);
    }

    // ---------- routing: bad ids and paths ----------

    [Theory]
    [InlineData("/api/tasks/not-a-guid")]   // non-guid id: no route matches
    [InlineData("/api/tasks/")]             // empty id segment: falls through to GetAll
    [InlineData("/api/tasks/%20")]          // whitespace as id: no route matches
    public async Task Get_BadIdFormat_NeverReturns500(string path)
    {
        var status = await Http.GetStatusAsync(_stack.Api, path);

        // the API must answer with a defined status (404 route miss / 400 / 200 list),
        // and never crash with an unhandled error
        Assert.True(
            status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.OK,
            $"Unexpected status for '{path}': {status}");
    }

    [Fact]
    public async Task Get_NonExistingGuid_Returns404()
    {
        var status = await Http.GetStatusAsync(_stack.Api, $"/api/tasks/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Delete_NonExistingGuid_Returns404()
    {
        using var response = await _stack.Api.DeleteAsync($"/api/tasks/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Delete_WithInvalidBody_IgnoredAndReturns404()
    {
        // DELETE must not require a body; with a missing task it still returns 404, not 400
        using var content = new StringContent("{\"garbage\":", Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/tasks/{Guid.NewGuid()}")
        {
            Content = content
        };
        var response = await _stack.Api.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/nonexistent")]
    [InlineData("/api/tasks/extra/segment")]
    [InlineData("/")]
    public async Task UnknownEndpoint_Returns404OrDefinedStatus_Never500(string path)
    {
        var status = await Http.GetStatusAsync(_stack.Api, path);

        Assert.True(
            status is HttpStatusCode.NotFound or HttpStatusCode.OK,
            $"Unexpected status for '{path}': {status}");
    }

    [Fact]
    public async Task UnknownSubPathOfTasks_IsRejected_Never500()
    {
        // POST /api/tasks/some-path: no such route. Routing answers 404 or 405,
        // both are correct; 500 is not.
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _stack.Api.PostAsync("/api/tasks/some-random-path", content);

        Assert.True(
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"Unexpected status: {response.StatusCode}");
    }

    [Fact]
    public async Task WrongMethod_OnTasksCollection_Returns405()
    {
        using var response = await _stack.Api.PatchAsync("/api/tasks",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task Put_OnNonExistingTask_Returns404()
    {
        var status = await Http.UpdateStatusAsync(
            _stack.Api, Guid.NewGuid(), "{\"status\":1}");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    // ---------- health and idempotent reads ----------

    [Fact]
    public async Task Health_ReportsOk()
    {
        var status = await Http.GetStatusAsync(_stack.Api, "/health");

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task Get_SameTaskTwice_ReturnsIdenticalBody()
    {
        var task = await Http.CreateTaskAsync(_stack.Api, "stable read");

        var first = await _stack.Api.GetAsync($"/api/tasks/{task.Id}");
        var second = await _stack.Api.GetAsync($"/api/tasks/{task.Id}");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(
            await first.Content.ReadAsStringAsync(),
            await second.Content.ReadAsStringAsync());
    }
}
