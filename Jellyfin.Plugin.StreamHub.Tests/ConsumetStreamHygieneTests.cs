using System;
using System.IO;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

/// <summary>
/// Guards the self-healing behaviour for stale Consumet stream pointers and duplicate movie files.
/// </summary>
public sealed class ConsumetStreamHygieneTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "streamhub-hygiene-" + Guid.NewGuid().ToString("N"));

    public ConsumetStreamHygieneTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Theory]
    [InlineData("https://stream.example.com/AnimeKai/Stream/consumet/hianime/26333.mkv", "26333", true)]
    [InlineData("https://stream.example.com/AnimeKai/Stream/consumet/hianime/26333.mkv", "50122", false)]
    [InlineData("http://consumet-proxy:3000/anime/hianime/stream/26333/master.m3u8", "26333", true)]
    [InlineData("http://consumet-proxy:3000/anime/hianime/stream/26333/master.m3u8", "1", false)]
    [InlineData("https://example.com/unknown/format.mkv", "26333", true)]
    public void StrmUrlMatchesEpisode_DetectsStalePointers(string url, string episodeId, bool expected)
    {
        Assert.Equal(expected, ConsumetStreamProvider.StrmUrlMatchesEpisode(url, episodeId));
    }

    [Fact]
    public void CleanupDuplicateMovieFiles_KeepsCanonicalPointerOnly()
    {
        var canonical = "Fate stay night Heavens Feel I Presage Flower (2017)";
        var stale = "Fatestay night heavens feel i presage flower";

        File.WriteAllText(Path.Combine(_tempDir, $"{canonical}.strm"), "https://example.com/canonical.mkv");
        File.WriteAllText(Path.Combine(_tempDir, $"{canonical}.nfo"), "<movie />");
        File.WriteAllText(Path.Combine(_tempDir, $"{stale}.strm"), "https://example.com/stale.mkv");
        File.WriteAllText(Path.Combine(_tempDir, $"{stale}.nfo"), "<movie />");
        File.WriteAllText(Path.Combine(_tempDir, "trailer.strm"), "https://example.com/trailer.mkv");
        File.WriteAllText(Path.Combine(_tempDir, "movie.nfo"), "<movie />");

        ConsumetEpisodeFallbackEnricher.CleanupDuplicateMovieFiles(_tempDir, canonical);

        Assert.True(File.Exists(Path.Combine(_tempDir, $"{canonical}.strm")));
        Assert.True(File.Exists(Path.Combine(_tempDir, $"{canonical}.nfo")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "trailer.strm")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "movie.nfo")));
        Assert.False(File.Exists(Path.Combine(_tempDir, $"{stale}.strm")));
        Assert.False(File.Exists(Path.Combine(_tempDir, $"{stale}.nfo")));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup of the test sandbox.
        }
    }
}
