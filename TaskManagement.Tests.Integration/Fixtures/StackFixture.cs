using System.Diagnostics;

namespace TaskManagement.IntegrationTests.Fixtures;

/// <summary>
/// Shared docker compose stack for integration tests: builds and starts
/// postgres + rabbitmq + listener + api once per test run (xUnit collection fixture),
/// waits until the API is healthy, and tears everything down at the end.
/// </summary>
public sealed class StackFixture : IAsyncLifetime
{
    public const string ApiBase = "http://localhost:8080";
    public const string ListenerBase = "http://localhost:8081";

    public HttpClient Api { get; } = new() { BaseAddress = new Uri(ApiBase) };
    public HttpClient Listener { get; } = new() { BaseAddress = new Uri(ListenerBase) };

    private static readonly SemaphoreSlim ComposeLock = new(1, 1);

    /// <summary>Executes a docker compose command in the repository root.</summary>
    public async Task RunComposeAsync(params string[] args)
    {
        await ComposeLock.WaitAsync();
        try
        {
            var repoRoot = FindRepositoryRoot();
            var psi = new ProcessStartInfo
            {
                FileName = "docker",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = repoRoot
            };
            psi.ArgumentList.Add("compose");
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var process = Process.Start(psi)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            var errors = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"docker compose {string.Join(' ', args)} failed (exit {process.ExitCode}):{Environment.NewLine}{output}{errors}");
            }
        }
        finally
        {
            ComposeLock.Release();
        }
    }

    /// <summary>Runs psql inside the postgres container, returns trimmed scalar result.</summary>
    public async Task<string> RunPsqlAsync(string sql)
    {
        var repoRoot = FindRepositoryRoot();
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = repoRoot
        };
        foreach (var a in new[]
                 {
                     "compose", "exec", "-T", "postgres",
                     "psql", "-U", "postgres", "-d", "tasks", "-t", "-A", "-c", sql
                 })
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"psql failed: {errors}");
        }

        return output.Trim();
    }

    public async Task InitializeAsync()
    {
        // Clean state from previous runs, then start fresh (migrations are applied by the API on startup).
        await RunComposeAsync("down", "-v");
        await RunComposeAsync("up", "--build", "-d");

        await WaitUntilHealthyAsync();
    }

    public async Task DisposeAsync()
    {
        await RunComposeAsync("down", "-v");
        Api.Dispose();
        Listener.Dispose();
    }

    private static string FindRepositoryRoot()
    {
        // The test project sits in <repo>/TaskManagement.Tests.Integration/bin/Debug/net8.0
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docker-compose.yml")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("docker-compose.yml not found");
    }

    private async Task WaitUntilHealthyAsync()
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var response = await Api.GetAsync("/health", cts.Token);
                if (response.IsSuccessStatusCode) return;
            }
            catch { /* stack still starting */ }
            await Task.Delay(3000);
        }
        throw new TimeoutException("Stack did not become healthy within 3 minutes");
    }
}

/// <summary>xUnit collection so all fixtures share one stack instance.</summary>
[CollectionDefinition("integration")]
public sealed class IntegrationCollection : ICollectionFixture<StackFixture>
{
}