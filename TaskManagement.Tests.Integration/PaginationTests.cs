using TaskManagement.IntegrationTests.Fixtures;
using Xunit;

namespace TaskManagement.IntegrationTests;

/// <summary>
/// Integration tests for list pagination on GET /api/tasks.
///
/// The list endpoint used to return the whole table; it now returns one page plus
/// a total, so large collections never have to be fetched (or sorted) in one shot.
/// These tests drive the real endpoint and assert the contract a client relies on:
/// a bounded page, a stable total, offset/limit honoured and unsafe values clamped
/// instead of causing a 500 or an unbounded scan.
/// </summary>
[Collection("integration")]
public sealed class PaginationTests
{
    private readonly StackFixture _stack;

    public PaginationTests(StackFixture stack) => _stack = stack;

    [Fact]
    public async Task DefaultCall_ReturnsPagedEnvelope_WithAppliedDefaults()
    {
        var page = await Http.GetPageAsync(_stack.Api);

        // the response is the paged envelope, not a bare array
        Assert.NotNull(page.Items);
        Assert.True(page.Total >= page.Items.Count);
        Assert.Equal(0, page.Offset);
        Assert.Equal(50, page.Limit); // ITaskService.DefaultPageSize echoed back
        Assert.True(page.Items.Count <= page.Limit,
            $"Returned {page.Items.Count} items for a limit of {page.Limit}");
    }

    [Fact]
    public async Task Limit_BoundsThePageSize_AndTotalReportsTheWholeSet()
    {
        // create a known batch with unique titles so they can be counted
        var marker = "page-" + Guid.NewGuid().ToString("N");
        const int batch = 25;
        await Task.WhenAll(Enumerable.Range(0, batch)
            .Select(i => Http.CreateTaskAsync(_stack.Api, $"{marker}-{i}")));

        var page = await Http.GetPageAsync(_stack.Api, offset: 0, limit: 10);

        Assert.Equal(10, page.Limit);
        Assert.Equal(10, page.Items.Count);
        // the total counts every matching row, not just the page
        Assert.True(page.Total >= batch,
            $"Total {page.Total} should include the {batch} tasks just created");
    }

    [Fact]
    public async Task Offset_AdvancesThroughPages_WithoutOverlapOrGaps()
    {
        // a dedicated batch, inserted in order; pagination orders by CreatedAt
        const int batch = 12;
        var created = new List<TaskDto>();
        for (int i = 0; i < batch; i++)
        {
            created.Add(await Http.CreateTaskAsync(_stack.Api, $"seq-{Guid.NewGuid():N}"));
        }

        // page through the collection two items at a time and collect the ids seen
        var seen = new List<Guid>();
        int offset = 0;
        while (true)
        {
            var page = await Http.GetPageAsync(_stack.Api, offset: offset, limit: 2);
            Assert.True(page.Items.Count <= 2);
            if (page.Items.Count == 0) break;

            seen.AddRange(page.Items.Select(x => x.Id));
            offset += 2;

            // a run-away loop guard: we never asked for more pages than the total allows
            if (offset > page.Total + 2) break;
        }

        // no duplicates across pages
        Assert.Equal(seen.Count, seen.Distinct().Count());

        // every task we created is reachable through some page
        foreach (var t in created)
        {
            Assert.Contains(t.Id, seen);
        }
    }

    [Fact]
    public async Task Offset_BeyondTotal_ReturnsEmptyPage_NotError()
    {
        var page = await Http.GetPageAsync(_stack.Api, offset: 1_000_000, limit: 10);

        Assert.Empty(page.Items);
        Assert.Equal(1_000_000, page.Offset);
        Assert.True(page.Total >= 0);
    }

    [Fact]
    public async Task Limit_AboveMax_IsClampedTo200_NotRejected()
    {
        // an oversized limit must be clamped, never trigger an unbounded read or a 500
        var page = await Http.GetPageAsync(_stack.Api, offset: 0, limit: 100_000);

        Assert.Equal(200, page.Limit); // ITaskService.MaxPageSize

        // read the raw response too: a 200 with the enveloped shape, not an error
        var response = await _stack.Api.GetAsync("/api/tasks?limit=100000");
        response.EnsureSuccessStatusCode();
        Assert.True(page.Items.Count <= 200);
    }

    [Fact]
    public async Task NegativeOffset_IsClampedToZero_NotRejected()
    {
        var page = await Http.GetPageAsync(_stack.Api, offset: -5, limit: 10);

        Assert.Equal(0, page.Offset);
        Assert.True(page.Items.Count <= 10);
    }

    [Fact]
    public async Task NonPositiveLimit_FallsBackToDefault50()
    {
        var page = await Http.GetPageAsync(_stack.Api, offset: 0, limit: 0);

        Assert.Equal(50, page.Limit);
    }

    [Fact]
    public async Task NonNumericLimit_Returns400()
    {
        // a malformed query value is a client error, not a server fault
        using var response = await _stack.Api.GetAsync("/api/tasks?limit=abc");

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Items_AreOrderedByCreatedAt_NewestFirst()
    {
        // seed a handful of ordered items so a page of them is meaningful
        for (int i = 0; i < 5; i++)
        {
            await Http.CreateTaskAsync(_stack.Api, $"ordered-{Guid.NewGuid():N}");
        }

        var page = await Http.GetPageAsync(_stack.Api, offset: 0, limit: 100);

        var timestamps = page.Items.Select(x => x.CreatedAt).ToList();
        var sortedDescending = timestamps.OrderByDescending(x => x).ToList();
        Assert.Equal(sortedDescending, timestamps);
    }
}
