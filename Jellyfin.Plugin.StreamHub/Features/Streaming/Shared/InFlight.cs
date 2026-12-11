using System.Collections.Concurrent;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

/// <summary>
/// Coalesces concurrent requests for the same key so only one upstream load runs at a time.
/// </summary>
public sealed class InFlight<T>(TimeSpan deadline)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<T>>> pending = new();

    public Task<T> GetAsync(string key, Func<CancellationToken, Task<T>> load, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return pending.GetOrAdd(key, _ => new Lazy<Task<T>>(() => RunAsync(key, load))).Value.WaitAsync(ct);
    }

    public int Count => pending.Count;

    private async Task<T> RunAsync(string key, Func<CancellationToken, Task<T>> load)
    {
        await Task.Yield();
        try
        {
            using var limit = new CancellationTokenSource(deadline);
            return await load(limit.Token);
        }
        finally
        {
            pending.TryRemove(key, out _);
        }
    }
}
