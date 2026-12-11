using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class VirtualLibraryCleanerTests : IDisposable
{
    private readonly string _tempRoot;

    public VirtualLibraryCleanerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "streamhub-vl-cleaner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void CleanupDisabledVirtualLibrary_RemovesStrmAndNfo_PreservesPhysicalVideos()
    {
        var moviesDir = Path.Combine(_tempRoot, "movies", "Test Movie");
        var seriesDir = Path.Combine(_tempRoot, "series", "Test Show", "Season 01");
        Directory.CreateDirectory(moviesDir);
        Directory.CreateDirectory(seriesDir);

        var movieStrm = Path.Combine(moviesDir, "Test Movie.strm");
        var movieNfo = Path.Combine(moviesDir, "Test Movie.nfo");
        var epStrm = Path.Combine(seriesDir, "S01E01.strm");
        var physicalMp4 = Path.Combine(seriesDir, "S01E02.mp4");

        File.WriteAllText(movieStrm, "https://example.com/movie.mp4");
        File.WriteAllText(movieNfo, "<movie />");
        File.WriteAllText(epStrm, "https://example.com/ep1.mp4");
        File.WriteAllText(physicalMp4, "real-video");

        var cfg = new PluginConfiguration
        {
            EnableMediathek = true,
            VirtualLibrary = { EnableVirtualLibrary = false, VirtualLibraryPath = _tempRoot }
        };

        var removed = VirtualLibraryCleaner.CleanupDisabledVirtualLibrary(cfg, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(3, removed);
        Assert.False(File.Exists(movieStrm));
        Assert.False(File.Exists(movieNfo));
        Assert.False(File.Exists(epStrm));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "movies")));
        Assert.True(File.Exists(physicalMp4));
    }

    [Fact]
    public void PruneStaleGeneratedFiles_KeepsActiveFilesAndRemovesStaleOnes()
    {
        var trendingDir = Path.Combine(_tempRoot, "Mediathek Top Streams");
        Directory.CreateDirectory(trendingDir);

        var activeStrm = Path.Combine(trendingDir, "Active.strm");
        var staleStrm = Path.Combine(trendingDir, "Stale.strm");
        var staleNfo = Path.Combine(trendingDir, "Stale.nfo");
        var realMkv = Path.Combine(trendingDir, "KeepMe.mkv");

        File.WriteAllText(activeStrm, "https://example.com/active.mp4");
        File.WriteAllText(staleStrm, "https://example.com/stale.mp4");
        File.WriteAllText(staleNfo, "<episodedetails />");
        File.WriteAllText(realMkv, "real-video");

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { activeStrm };
        var removed = VirtualLibraryCleaner.PruneStaleGeneratedFiles(trendingDir, keep, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(2, removed);
        Assert.True(File.Exists(activeStrm));
        Assert.True(File.Exists(realMkv));
        Assert.False(File.Exists(staleStrm));
        Assert.False(File.Exists(staleNfo));
    }
}
