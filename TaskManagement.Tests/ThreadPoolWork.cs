namespace TaskManagement.Tests;

/// <summary>
/// Helpers for writing concurrency stress tests without poisoning the shared
/// thread pool used by every other test in the assembly.
/// </summary>
internal static class ThreadPoolWork
{
    /// <summary>Iterations performed between scheduler yields.</summary>
    private const int ChunkSize = 512;

    /// <summary>
    /// Runs <paramref name="body"/> repeatedly until <paramref name="token"/> is
    /// cancelled, yielding to the scheduler between chunks.
    /// An uninterrupted spin loop would occupy its pool thread for the whole run and
    /// starve the async tests executing in parallel with it: their continuations would
    /// wait for a free worker, so unrelated timing assertions would fail on a small
    /// CI runner. Yielding keeps the load but lets those work items make progress.
    /// </summary>
    public static async Task LoopUntilCancelledAsync(CancellationToken token, Action body)
    {
        while (!token.IsCancellationRequested)
        {
            for (int i = 0; i < ChunkSize && !token.IsCancellationRequested; i++)
            {
                body();
            }

            // release the worker so pending work items can run
            await Task.Yield();
        }
    }
}