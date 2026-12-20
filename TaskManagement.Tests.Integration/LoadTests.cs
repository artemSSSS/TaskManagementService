using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using TaskManagement.IntegrationTests.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace TaskManagement.IntegrationTests;

/// <summary>Percentile statistics over latencies.</summary>
internal sealed record LatencyStats(
    int Count,
    double MeanMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs)
{
    public static LatencyStats From(List<double> latencyMs)
    {
        var sorted = latencyMs.OrderBy(x => x).ToList();
        double Percentile(double p) =>
            sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p / 100 * sorted.Count) - 1)];

        return new LatencyStats(
            sorted.Count,
            sorted.Average(),
            Percentile(50),
            Percentile(95),
            Percentile(99),
            sorted.Max());
    }

    public override string ToString() =>
        $"n={Count}, mean={MeanMs:F1}ms, p50={P50Ms:F1}ms, p95={P95Ms:F1}ms, p99={P99Ms:F1}ms, max={MaxMs:F1}ms";
}

/// <summary>
/// Load tests against the full docker compose stack: sustained throughput,
/// burst handling, mixed read/write traffic, update storms and a short soak.
/// These validate the production focus of the role: performance and scalability.
///
/// The tests use unique titles and do not depend on other tests' state.
/// They are marked with the Load trait so they can be excluded from quick runs:
///   dotnet test --filter "Category!=Load"
/// They are intentionally NOT part of CI: the thresholds measure runner
/// hardware (shared 2-core VMs), so they are designed to be run locally.
/// </summary>
[Collection("integration")]
[Trait("Category", "Load")]
public sealed class LoadTests
{
    private readonly StackFixture _stack;
    private readonly ITestOutputHelper _output;

    public LoadTests(StackFixture stack, ITestOutputHelper output)
    {
        _stack = stack;
        _output = output;
    }

    // ------------------------------------------------------------------
    // 1. Sustained write load
    // ------------------------------------------------------------------

    [Fact]
    public async Task SustainedWriteLoad_NoErrors_LatencyWithinBounds()
    {
        const int totalRequests = 500;
        const int concurrency = 16;

        var latencies = new ConcurrentQueue<double>();
        var errors = new ConcurrentQueue<Exception>();

        var sw = Stopwatch.StartNew();
        await ParallelForEachAsync(0, totalRequests, concurrency, async _ =>
        {
            try
            {
                var reqSw = Stopwatch.StartNew();
                await Http.CreateTaskAsync(_stack.Api, $"load-create-{Guid.NewGuid():N}");
                reqSw.Stop();
                latencies.Enqueue(reqSw.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex) { errors.Enqueue(ex); }
        });
        sw.Stop();

        Assert.Empty(errors);

        var stats = LatencyStats.From(latencies.ToList());
        _output.WriteLine($"[SustainedWriteLoad] {stats}, total {sw.Elapsed.TotalSeconds:F1}s");

        // no failed requests at all under sustained load
        Assert.Equal(totalRequests, stats.Count);
        // p95 under 2s on a dev machine (generous, but catches serialization/deadlocks)
        Assert.True(stats.P95Ms < 2000, $"p95 too high: {stats}");
        // minimum throughput: at least 100 creates/sec overall
        Assert.True(sw.Elapsed.TotalSeconds < totalRequests / 100.0,
            $"Too slow: {totalRequests} creates took {sw.Elapsed.TotalSeconds:F1}s");
    }

    // ------------------------------------------------------------------
    // 2. Burst load (cold connection pools, JIT, etc.)
    // ------------------------------------------------------------------

    [Fact]
    public async Task BurstLoad_SuddenSpike_AllRequestsSucceed()
    {
        const int burstSize = 100;
        const int concurrency = 32;

        var errors = new ConcurrentQueue<Exception>();
        var statuses = new ConcurrentQueue<HttpStatusCode>();

        // warm up connections first: measure a real burst, not a cold start
        await Http.CreateTaskAsync(_stack.Api, "burst-warmup");

        await ParallelForEachAsync(0, burstSize, concurrency, async _ =>
        {
            try
            {
                using var content = new StringContent(
                    JsonSerializer.Serialize(new { title = $"burst-{Guid.NewGuid():N}" }),
                    Encoding.UTF8, "application/json");
                var response = await _stack.Api.PostAsync("/api/tasks", content);
                statuses.Enqueue(response.StatusCode);
            }
            catch (Exception ex) { errors.Enqueue(ex); }
        });

        Assert.Empty(errors);
        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.Created, s));
        Assert.Equal(burstSize, statuses.Count);
    }

    // ------------------------------------------------------------------
    // 3. Mixed read/write load (realistic traffic: ~80% reads)
    // ------------------------------------------------------------------

    [Fact]
    public async Task MixedReadWriteLoad_ReadsFastAndWritesDurable()
    {
        // seed data to read
        var seeds = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(i => Http.CreateTaskAsync(_stack.Api, $"seed-{i}")));

        const int totalOps = 400;
        var rng = new Random(42);

        var readLatencies = new ConcurrentQueue<double>();
        var failures = new ConcurrentQueue<Exception>();
        var created = new ConcurrentQueue<TaskDto>();
        var readCount = 0;

        await ParallelForEachAsync(0, totalOps, 12, async _ =>
        {
            try
            {
                bool isRead = rng.Next(100) < 80;
                var reqSw = Stopwatch.StartNew();
                if (isRead)
                {
                    var seed = seeds[rng.Next(seeds.Length)];
                    var response = await _stack.Api.GetAsync($"/api/tasks/{seed.Id}");
                    reqSw.Stop();
                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        throw new InvalidOperationException($"Read returned {response.StatusCode}");
                    }
                    Interlocked.Increment(ref readCount);
                    readLatencies.Enqueue(reqSw.Elapsed.TotalMilliseconds);
                }
                else
                {
                    var task = await Http.CreateTaskAsync(
                        _stack.Api, $"mixed-{Guid.NewGuid():N}");
                    reqSw.Stop();
                    created.Enqueue(task);
                }
            }
            catch (Exception ex) { failures.Enqueue(ex); }
        });

        _output.WriteLine($"[MixedReadWriteLoad] reads: {LatencyStats.From(readLatencies.ToList())}");

        Assert.Empty(failures);
        Assert.All(readLatencies.ToList(), ms => Assert.True(ms < 2000, $"Slow read: {ms}ms"));
        Assert.Equal(totalOps - readCount, created.Count);

        // written tasks are durable: readable afterwards
        foreach (var t in created.Take(5))
        {
            Assert.Equal(HttpStatusCode.OK,
                await Http.GetStatusAsync(_stack.Api, $"/api/tasks/{t.Id}"));
        }
    }

    // ------------------------------------------------------------------
    // 4. Update storm on distinct tasks + event delivery under load
    // ------------------------------------------------------------------

    [Fact]
    public async Task UpdateStorm_EveryUpdateSucceeds_AndEventsKeepFlowing()
    {
        const int taskCount = 50;
        var tasks = await Task.WhenAll(Enumerable.Range(0, taskCount)
            .Select(i => Http.CreateTaskAsync(_stack.Api, $"storm-{Guid.NewGuid():N}")));

        var errors = new ConcurrentQueue<Exception>();
        var sw = Stopwatch.StartNew();

        await ParallelForEachAsync(0, taskCount, 10, async i =>
        {
            try
            {
                await Http.UpdateTaskAsync(_stack.Api, tasks[i].Id, "{\"status\":2}");
            }
            catch (Exception ex) { errors.Enqueue(ex); }
        });
        sw.Stop();
        _output.WriteLine($"[UpdateStorm] {taskCount} updates in {sw.Elapsed.TotalSeconds:F1}s");

        Assert.Empty(errors);

        // after the storm the listener eventually receives all Updated events
        // via RabbitMQ (the sync channel is best-effort and may drop some)
        var deadline = DateTime.UtcNow.AddSeconds(45);
        var taskIds = tasks.Select(t => t.Id).ToHashSet();
        int updatedEvents = 0;
        while (DateTime.UtcNow < deadline)
        {
            var events = await Http.GetListenerEventsAsync(_stack.Listener);
            updatedEvents = events.Count(e =>
                e.EventType == "Updated" && taskIds.Contains(e.TaskId));
            if (updatedEvents >= taskCount) break;
            await Task.Delay(2000);
        }

        Assert.True(updatedEvents >= taskCount,
            $"Only {updatedEvents}/{taskCount} Updated events reached the listener");
    }

    // ------------------------------------------------------------------
    // 5. Short soak: stability over time, no latency degradation
    // ------------------------------------------------------------------

    [Fact]
    public async Task ShortSoak_ServiceStaysHealthy_LatencyDoesNotDegrade()
    {
        const int totalRequests = 600;
        const int concurrency = 8;

        var firstHalf = new ConcurrentQueue<double>();
        var secondHalf = new ConcurrentQueue<double>();
        var errors = new ConcurrentQueue<Exception>();
        int completed = 0;

        await ParallelForEachAsync(0, totalRequests, concurrency, async _ =>
        {
            try
            {
                var reqSw = Stopwatch.StartNew();
                await Http.CreateTaskAsync(_stack.Api, $"soak-{Guid.NewGuid():N}");
                reqSw.Stop();

                var slot = Interlocked.Increment(ref completed) <= totalRequests / 2
                    ? firstHalf
                    : secondHalf;
                slot.Enqueue(reqSw.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex) { errors.Enqueue(ex); }
        });

        // the API stays healthy throughout
        Assert.Equal(HttpStatusCode.OK,
            await Http.GetStatusAsync(_stack.Api, "/health"));

        Assert.Empty(errors);

        // no severe degradation between the first and second half of the run
        var first = LatencyStats.From(firstHalf.ToList());
        var second = LatencyStats.From(secondHalf.ToList());
        _output.WriteLine($"[ShortSoak] first half: {first}");
        _output.WriteLine($"[ShortSoak] second half: {second}");
        Assert.True(second.P95Ms < first.P95Ms * 3 + 500,
            $"Latency degraded: first half {first}, second half {second}");
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    /// <summary>Runs an async body over a range with bounded parallelism.</summary>
    private static async Task ParallelForEachAsync(
        int start, int end, int degreeOfParallelism, Func<int, Task> body)
    {
        var throttler = new SemaphoreSlim(degreeOfParallelism);
        var tasks = Enumerable.Range(start, end - start).Select(async i =>
        {
            await throttler.WaitAsync();
            try { await body(i); }
            finally { throttler.Release(); }
        });
        await Task.WhenAll(tasks);
    }
}