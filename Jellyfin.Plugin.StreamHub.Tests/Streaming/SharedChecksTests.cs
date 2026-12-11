using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests.Streaming;

public class SharedChecksTests
{
    [Fact]
    public async Task FreshCache_CoalescesConcurrentRequests_AndKeepsStaleOnFailure()
    {
        var now = DateTimeOffset.UtcNow;
        var calls = 0;
        var shouldFail = false;

        using var cache = new FreshCache<string>(
            usable: v => !string.IsNullOrEmpty(v),
            size: 100,
            clock: () => now);

        var t1 = cache.GetAsync("k1", TimeSpan.FromMinutes(5), async ct =>
        {
            await Task.Delay(30, ct);
            Interlocked.Increment(ref calls);
            return "v1";
        }, CancellationToken.None);

        var t2 = cache.GetAsync("k1", TimeSpan.FromMinutes(5), _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("v1");
        }, CancellationToken.None);

        var results = await Task.WhenAll(t1, t2);
        results.Should().Equal("v1", "v1");
        calls.Should().Be(1);

        // Advance past fresh lifetime and simulate upstream failure -> stale value returned
        now = now.AddMinutes(10);
        shouldFail = true;
        var stale = await cache.GetAsync("k1", TimeSpan.FromMinutes(5), _ =>
        {
            if (shouldFail)
            {
                throw new ProviderException("upstream down");
            }

            return Task.FromResult("v2");
        }, CancellationToken.None);

        stale.Should().Be("v1");
    }

    [Fact]
    public async Task InFlight_DeduplicatesConcurrentLoads()
    {
        var inflight = new InFlight<int>(TimeSpan.FromSeconds(5));
        var count = 0;

        var tasks = Enumerable.Range(0, 5).Select(_ => inflight.GetAsync("same", async ct =>
        {
            await Task.Delay(30, ct);
            return Interlocked.Increment(ref count);
        }, CancellationToken.None));

        var results = await Task.WhenAll(tasks);
        results.Should().OnlyContain(v => v == 1);
        count.Should().Be(1);
    }

    [Fact]
    public void CatalogBreaker_TripsAfterLimit_AndRecoversAfterThreePasses()
    {
        var now = DateTime.UtcNow;
        var breaker = new CatalogBreaker(limit: 3, window: TimeSpan.FromMinutes(2), probed: true);

        breaker.Usable(now).Should().BeTrue();
        breaker.Failure(now, "HTTP 502");
        breaker.Failure(now, "HTTP 502");
        breaker.Usable(now).Should().BeTrue();

        breaker.Failure(now, "HTTP 502");
        breaker.Usable(now).Should().BeFalse();

        // Recovery needs 3 passed checks
        breaker.Checked(now.AddMinutes(1), null);
        breaker.Usable(now.AddMinutes(1)).Should().BeFalse();
        breaker.Checked(now.AddMinutes(2), null);
        breaker.Usable(now.AddMinutes(2)).Should().BeFalse();
        breaker.Checked(now.AddMinutes(3), null);
        breaker.Usable(now.AddMinutes(3)).Should().BeTrue();
    }
}
