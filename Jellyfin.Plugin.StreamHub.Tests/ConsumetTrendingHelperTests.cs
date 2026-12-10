using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class ConsumetTrendingHelperTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"animekai_trending_{Guid.NewGuid():N}");

    public ConsumetTrendingHelperTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void UpdateTrendingMarker_WritesMarkerForTrendingAndRemovesWhenPinned()
    {
        var showDir = Path.Combine(_tempRoot, "Solo Leveling");
        Directory.CreateDirectory(showDir);

        ConsumetTrendingHelper.UpdateTrendingMarker(showDir, "solo-leveling-1", isSubscribed: false);
        var markerPath = Path.Combine(showDir, ConsumetTrendingHelper.MarkerFileName);
        Assert.True(File.Exists(markerPath));
        var marker = ConsumetTrendingHelper.TryReadMarker(markerPath);
        Assert.NotNull(marker);
        Assert.Equal("solo-leveling-1", marker!.Slug);

        ConsumetTrendingHelper.UpdateTrendingMarker(showDir, "solo-leveling-1", isSubscribed: true);
        Assert.False(File.Exists(markerPath));
    }

    [Fact]
    public void PruneExpiredTrendingFolders_RespectsGracePeriodAndPinning()
    {
        var expiredDir = Path.Combine(_tempRoot, "Expired Show");
        var graceDir = Path.Combine(_tempRoot, "In Grace Show");
        var pinnedDir = Path.Combine(_tempRoot, "Pinned Show");
        var activeDir = Path.Combine(_tempRoot, "Active Show");
        var manualDir = Path.Combine(_tempRoot, "Manual Show");
        foreach (var d in new[] { expiredDir, graceDir, pinnedDir, activeDir, manualDir })
        {
            Directory.CreateDirectory(d);
        }

        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(expiredDir, ConsumetTrendingHelper.MarkerFileName),
            $"{{\"slug\":\"expired-1\",\"lastSeenUtc\":\"{now.AddDays(-8):O}\"}}");
        File.WriteAllText(Path.Combine(graceDir, ConsumetTrendingHelper.MarkerFileName),
            $"{{\"slug\":\"grace-2\",\"lastSeenUtc\":\"{now.AddDays(-3):O}\"}}");
        File.WriteAllText(Path.Combine(pinnedDir, ConsumetTrendingHelper.MarkerFileName),
            $"{{\"slug\":\"pinned-3\",\"lastSeenUtc\":\"{now.AddDays(-20):O}\"}}");
        File.WriteAllText(Path.Combine(activeDir, ConsumetTrendingHelper.MarkerFileName),
            $"{{\"slug\":\"active-4\",\"lastSeenUtc\":\"{now.AddDays(-10):O}\"}}");

        var subscribed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "pinned-3" };
        var activeTrending = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "active-4" };

        var pruned = ConsumetTrendingHelper.PruneExpiredTrendingFolders(
            new[] { _tempRoot },
            subscribed,
            activeTrending,
            graceDays: 7,
            NullLogger.Instance,
            nowUtc: now);

        Assert.Equal(1, pruned);
        Assert.False(Directory.Exists(expiredDir));
        Assert.True(Directory.Exists(graceDir));
        Assert.True(Directory.Exists(pinnedDir));
        Assert.False(File.Exists(Path.Combine(pinnedDir, ConsumetTrendingHelper.MarkerFileName)));
        Assert.True(Directory.Exists(activeDir));
        Assert.True(Directory.Exists(manualDir));
    }
}
