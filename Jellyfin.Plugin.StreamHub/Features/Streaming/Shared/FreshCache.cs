using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

/// <summary>
/// Stale-while-revalidate TTL cache with 24h fallback retention and single-flight refresh.
/// </summary>
public sealed class FreshCache<T>(
    Func<T, bool> usable,
    int size = 1000,
    Func<DateTimeOffset>? clock = null,
    Action<Exception>? failed = null,
    string? name = null) : IDisposable
{
    private sealed record Entry(T Value, DateTimeOffset FreshUntil, DateTimeOffset Expires);

    private readonly MemoryCache cache = CacheRegistry.Track(name, new(new MemoryCacheOptions { SizeLimit = size }));
    private readonly ConcurrentDictionary<string, Lazy<Task<T>>> pending = new();

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    public async Task<T> GetAsync(string key, TimeSpan lifetime, Func<CancellationToken, Task<T>> load, CancellationToken ct, bool spare = true)
    {
        ct.ThrowIfCancellationRequested();
        if (cache.TryGetValue<Entry>(key, out var saved))
        {
            if (saved!.FreshUntil <= Now && spare)
            {
                _ = Load(key, lifetime, load, saved);
            }

            return saved.Value;
        }

        return await Load(key, lifetime, load, null).WaitAsync(ct);
    }

    private Task<T> Load(string key, TimeSpan lifetime, Func<CancellationToken, Task<T>> load, Entry? saved) =>
        pending.GetOrAdd(key, _ => new Lazy<Task<T>>(() => RunAsync(key, lifetime, load, saved))).Value;

    private async Task<T> RunAsync(string key, TimeSpan lifetime, Func<CancellationToken, Task<T>> load, Entry? saved)
    {
        await Task.Yield();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var result = await load(limit.Token);
            if (usable(result))
            {
                Store(key, new Entry(result, Now + lifetime, DateTimeOffset.UtcNow.AddHours(24)));
            }
            else if (saved is not null)
            {
                return Retry(key, saved);
            }

            return result;
        }
        catch (Exception ex) when (saved is not null)
        {
            failed?.Invoke(ex);
            return Retry(key, saved);
        }
        finally
        {
            pending.TryRemove(key, out _);
        }
    }

    private T Retry(string key, Entry saved)
    {
        Store(key, saved with { FreshUntil = Now.AddSeconds(30) });
        return saved.Value;
    }

    private void Store(string key, Entry entry) =>
        cache.Set(key, entry, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = entry.Expires });

    public void Forget(string key) => cache.Remove(key);

    public bool TryPeek(string key, out T value)
    {
        var found = cache.TryGetValue<Entry>(key, out var saved);
        value = found ? saved!.Value : default!;
        return found;
    }

    public void Dispose() => cache.Dispose();
}
