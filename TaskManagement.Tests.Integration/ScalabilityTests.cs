using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using TaskManagement.IntegrationTests.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace TaskManagement.IntegrationTests;

/// <summary>
/// High-load scalability tests for the sync/async decision.
///
/// The assignment says "imagine a large system under high load" - these tests
/// push the stack harder than the functional suite and answer two questions:
///
///   1. Where does the write p99 start to grow as concurrency rises?
///   2. Does the write (asynchronous) path degrade when a subscriber slows down?
///      And what does the synchronous history read cost compared with a local read?
///
/// They are marked with the Load trait so quick/CI runs can exclude them
/// (dotnet test --filter "Category!=Load"). Thresholds are deliberately generous
/// because the numbers depend on the machine; the value is in the printed curve.
/// </summary>
[Collection("integration")]
[Trait("Category", "Load")]
public sealed class ScalabilityTests
{
    private readonly StackFixture _stack;
    private readonly ITestOutputHelper _output;

    public ScalabilityTests(StackFixture stack, ITestOutputHelper output)
    {
        _stack = stack;
        _output = output;
    }

    // ------------------------------------------------------------------
    // 1. The p99 curve: identical write workload at rising concurrency.
    //    Exactly the "where does p99 grow" question, one row per level.
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public async Task Writes_P99AcrossConcurrencyLevels(int concurrency)
    {
        const int total = 250;

        var latencies = new ConcurrentQueue<double>();
        var errors = new ConcurrentQueue<Exception>();

        // Warm up JIT/connection pools so the first level isn't polluted by cold-start noise.
        await Http.CreateTaskAsync(_stack.Api, "scale-warmup");

        var sw = Stopwatch.StartNew();
        await ForEachAsync(total, concurrency, async _ =>
        {
            var rsw = Stopwatch.StartNew();
            try
            {
                await Http.CreateTaskAsync(_stack.Api, $"scale-c{concurrency}-{Guid.NewGuid():N}");
                latencies.Enqueue(rsw.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex) { errors.Enqueue(ex); }
        });
        sw.Stop();

        Assert.Empty(errors);

        var stats = LatencyStats.From(latencies.ToList());
        var rps = total / sw.Elapsed.TotalSeconds;
        _output.WriteLine(
            $"[WriteScale c={concurrency,3}] {stats}; throughput={rps:F0} req/s; total={sw.Elapsed.TotalSeconds:F1}s");

        Assert.Equal(total, stats.Count);
        // Generous ceiling: the goal is to observe the curve, not to fail a shared VM.
        Assert.True(stats.P99Ms < 5000,
            $"p99 out of bounds at concurrency {concurrency}: {stats}");
        // A collapse in throughput would point at connection/serialization problems.
        Assert.True(sw.Elapsed.TotalSeconds < total / 20.0,
            $"Throughput collapsed at concurrency {concurrency}: {total} writes in {sw.Elapsed.TotalSeconds:F1}s");
    }

    // ------------------------------------------------------------------
    // 2. Asynchronous writes must NOT couple to the subscriber.
    //    With the listener dead, high-load writes must stay as fast as usual.
    // ------------------------------------------------------------------

    [Fact]
    public async Task AsyncWrites_ListenerDown_WritesStayFastUnderHighLoad()
    {
        const int total = 300;
        const int concurrency = 24;

        await _stack.RunComposeAsync("stop", "listener");
        try
        {
            // Warm-up: not measured, so we don't attribute a cold-start blip to the outage.
            await Http.CreateTaskAsync(_stack.Api, "scale-listenerdown-warmup");

            var latencies = new ConcurrentQueue<double>();
            var errors = new ConcurrentQueue<Exception>();
            await ForEachAsync(total, concurrency, async _ =>
            {
                var rsw = Stopwatch.StartNew();
                try
                {
                    await Http.CreateTaskAsync(_stack.Api, $"listenerdown-{Guid.NewGuid():N}");
                    latencies.Enqueue(rsw.Elapsed.TotalMilliseconds);
                }
                catch (Exception ex) { errors.Enqueue(ex); }
            });

            Assert.Empty(errors);

            var stats = LatencyStats.From(latencies.ToList());
            _output.WriteLine($"[AsyncWriteListenerDown] {stats}");
            Assert.Equal(total, stats.Count);

            // The proof of the async decision: a dead subscriber does not move write latency.
            Assert.True(stats.P99Ms < 3000,
                $"Writes slowed down with the listener dead ({stats}) - the write path must stay decoupled from subscribers");
        }
        finally
        {
            await _stack.RunComposeAsync("start", "listener");
        }
    }

    // ------------------------------------------------------------------
    // 3. The price of the synchronous choice: a history read goes over HTTP
    //    to the listener, a local read does not. Measure both under load.
    // ------------------------------------------------------------------

    [Fact]
    public async Task SyncHistoryRead_vs_LocalRead_P99ContrastUnderLoad()
    {
        var seeds = await Task.WhenAll(Enumerable.Range(0, 40)
            .Select(i => Http.CreateTaskAsync(_stack.Api, $"contrast-seed-{i}")));
        await Http.CreateTaskAsync(_stack.Api, "contrast-warmup");

        const int totalOps = 400;
        const int concurrency = 32;

        var local = new ConcurrentQueue<double>();
        var sync = new ConcurrentQueue<double>();
        var errors = new ConcurrentQueue<Exception>();

        await ForEachAsync(totalOps, concurrency, async i =>
        {
            var target = seeds[i % seeds.Length];
            var rsw = Stopwatch.StartNew();
            try
            {
                if (i % 2 == 0)
                {
                    var status = await Http.GetStatusAsync(_stack.Api, $"/api/tasks/{target.Id}");
                    rsw.Stop();
                    if (status != HttpStatusCode.OK)
                        throw new InvalidOperationException($"Local read returned {status}");
                    local.Enqueue(rsw.Elapsed.TotalMilliseconds);
                }
                else
                {
                    var status = await Http.GetTaskHistoryStatusAsync(_stack.Api, target.Id);
                    rsw.Stop();
                    if (status != HttpStatusCode.OK)
                        throw new InvalidOperationException($"Sync history read returned {status}");
                    sync.Enqueue(rsw.Elapsed.TotalMilliseconds);
                }
            }
            catch (Exception ex) { errors.Enqueue(ex); }
        });

        Assert.Empty(errors);

        var localStats = LatencyStats.From(local.ToList());
        var syncStats = LatencyStats.From(sync.ToList());
        _output.WriteLine($"[ReadContrast local-DB ] {localStats}");
        _output.WriteLine($"[ReadContrast sync-HTTP] {syncStats}");
        _output.WriteLine(
            $"[ReadContrast] p99 delta = {syncStats.P99Ms - localStats.P99Ms:F1} ms - the price of the synchronous call");

        Assert.True(syncStats.P99Ms < 3000,
            $"Synchronous history read too slow under load: {syncStats}");
    }

    // ------------------------------------------------------------------
    // 4. Sustained high load: does write latency degrade over time?
    //    Split the run into 4 equal time buckets and compare p99 first vs last.
    // ------------------------------------------------------------------

    [Fact]
    public async Task SustainedHighLoad_WritesDoNotDegradeOverTime()
    {
        const int total = 1500;
        const int concurrency = 32;

        await Http.CreateTaskAsync(_stack.Api, "soak2-warmup");

        var samples = new ConcurrentQueue<(double T, double Latency)>();
        var errors = new ConcurrentQueue<Exception>();

        var sw = Stopwatch.StartNew();
        await ForEachAsync(total, concurrency, async _ =>
        {
            var rsw = Stopwatch.StartNew();
            try
            {
                await Http.CreateTaskAsync(_stack.Api, $"soak2-{Guid.NewGuid():N}");
                samples.Enqueue((sw.Elapsed.TotalMilliseconds, rsw.Elapsed.TotalMilliseconds));
            }
            catch (Exception ex) { errors.Enqueue(ex); }
        });
        sw.Stop();

        Assert.Empty(errors);
        Assert.Equal(total, samples.Count);

        var all = samples.ToList();
        var tMax = all.Max(s => s.T);
        var buckets = new List<double>[4];
        for (var b = 0; b < buckets.Length; b++) buckets[b] = new List<double>();
        foreach (var s in all)
        {
            var idx = tMax <= 0 ? 0 : Math.Min(3, (int)(s.T / tMax * 4));
            buckets[idx].Add(s.Latency);
        }

        Assert.All(buckets, b => Assert.True(b.Count > 0,
            "empty time bucket - workload finished too quickly to measure"));

        var stats = buckets.Select(LatencyStats.From).ToList();
        for (var b = 0; b < stats.Count; b++)
            _output.WriteLine($"[SustainedQ{b + 1}/4] {stats[b]}");

        // The write path must be stable over the run: no runaway latency growth.
        Assert.True(stats[3].P99Ms < stats[0].P99Ms * 5 + 500,
            $"Write p99 degraded over the run: Q1 {stats[0]}, Q4 {stats[3]}");
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    /// <summary>Runs an async body <paramref name="count"/> times with bounded parallelism.</summary>
    private static async Task ForEachAsync(int count, int degreeOfParallelism, Func<int, Task> body)
    {
        var throttler = new SemaphoreSlim(degreeOfParallelism);
        var tasks = Enumerable.Range(0, count).Select(async i =>
        {
            await throttler.WaitAsync();
            try { await body(i); }
            finally { throttler.Release(); }
        });
        await Task.WhenAll(tasks);
    }
}
