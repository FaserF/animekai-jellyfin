using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class ConsumetPrefetchTests
{
    [Fact]
    public void SelectNextPrefetchStrmPath_CrossesSeasonBoundaryToSeason2Episode1()
    {
        var candidates = new[]
        {
            ("/tv/Show/Season 01/Show - S01E11.strm", 1, 11),
            ("/tv/Show/Season 01/Show - S01E12.strm", 1, 12),
            ("/tv/Show/Season 02/Show - S02E01.strm", 2, 1),
            ("/tv/Show/Season 02/Show - S02E02.strm", 2, 2),
        };

        var next = ConsumetStreamProvider.SelectNextPrefetchStrmPath(candidates, curSeason: 1, curNum: 12);
        Assert.Equal("/tv/Show/Season 02/Show - S02E01.strm", next);
    }

    [Fact]
    public void SelectNextPrefetchStrmPath_DoesNotJumpFromSeason0ToSeason1()
    {
        var candidates = new[]
        {
            ("/tv/Show/Season 00/Show - S00E01.strm", 0, 1),
            ("/tv/Show/Season 01/Show - S01E01.strm", 1, 1),
        };

        var next = ConsumetStreamProvider.SelectNextPrefetchStrmPath(candidates, curSeason: 0, curNum: 1);
        Assert.Null(next);
    }

    [Fact]
    public void FindNextStrmOnDisk_FindsSeason2Episode1WhenLastOfSeason1()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "animekai_prefetch_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var s1 = Path.Combine(tmp, "Season 01");
            var s2 = Path.Combine(tmp, "Season 02");
            Directory.CreateDirectory(s1);
            Directory.CreateDirectory(s2);
            var s1e12 = Path.Combine(s1, "Show - S01E12.strm");
            var s2e01 = Path.Combine(s2, "Show - S02E01.strm");
            File.WriteAllText(s1e12, "https://example/1.mkv");
            File.WriteAllText(s2e01, "https://example/2.mkv");

            var found = ConsumetStreamProvider.FindNextStrmOnDisk(s1e12, 1, 12);
            Assert.Equal(s2e01, found);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SelectNextPrefetchStrmPath_PrefetchesInlineSpecialBeforeEpisodeAndResumesAfter()
    {
        var candidates = new[]
        {
            new ConsumetStreamProvider.PrefetchCandidate("/tv/Show/Season 01/Show - S01E05.strm", 1, 5),
            new ConsumetStreamProvider.PrefetchCandidate("/tv/Show/Season 00/Show - S00E01.strm", 0, 1, AirsBeforeSeason: 1, AirsBeforeEpisode: 6),
            new ConsumetStreamProvider.PrefetchCandidate("/tv/Show/Season 01/Show - S01E06.strm", 1, 6),
            new ConsumetStreamProvider.PrefetchCandidate("/tv/Show/Season 00/Show - S00E02.strm", 0, 2, AirsAfterSeason: 1),
            new ConsumetStreamProvider.PrefetchCandidate("/tv/Show/Season 02/Show - S02E01.strm", 2, 1),
        };

        var afterEp5 = ConsumetStreamProvider.SelectNextPrefetchStrmPath(candidates, curSeason: 1, curNum: 5);
        Assert.Equal("/tv/Show/Season 00/Show - S00E01.strm", afterEp5);

        var afterSpecial1 = ConsumetStreamProvider.SelectNextPrefetchStrmPath(candidates, curSeason: 0, curNum: 1, curAirsBeforeSeason: 1, curAirsBeforeEpisode: 6);
        Assert.Equal("/tv/Show/Season 01/Show - S01E06.strm", afterSpecial1);

        var afterEp6 = ConsumetStreamProvider.SelectNextPrefetchStrmPath(candidates, curSeason: 1, curNum: 6);
        Assert.Equal("/tv/Show/Season 00/Show - S00E02.strm", afterEp6);

        var afterSpecial2 = ConsumetStreamProvider.SelectNextPrefetchStrmPath(candidates, curSeason: 0, curNum: 2, curAirsAfterSeason: 1);
        Assert.Equal("/tv/Show/Season 02/Show - S02E01.strm", afterSpecial2);
    }

    [Theory]
    [InlineData("/data/emby/Movies/Test.mkv", true)]
    [InlineData("/data/youtube/Channel/Video.mp4", true)]
    [InlineData("/data/mediathek/Show/Ep1.strm", true)]
    [InlineData("/data/tv/Masamune/Season 02/Ep1.strm", false)]
    public void IsExternalPluginLibraryPath_SkipsEmbyYouTubeMediathek(string path, bool expected)
    {
        Assert.Equal(expected, Jellyfin.Plugin.StreamHub.Providers.AnimeKaiNfoReader.IsExternalPluginLibraryPath(path));
    }

    [Fact]
    public void ConsumetExcludedShows_IsConfigurable()
    {
        var cfg = new Jellyfin.Plugin.StreamHub.Configuration.PluginConfiguration
        {
            ConsumetExcludedShows = "take-us-home,pokemon"
        };
        Assert.Contains("take-us-home", cfg.ConsumetExcludedShows, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("pokemon", cfg.ConsumetExcludedShows, StringComparison.OrdinalIgnoreCase);
    }
}
