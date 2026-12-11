using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Jellyfin.Plugin.StreamHub.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class EpisodeTitleNfoTests
{
    [Theory]
    [InlineData("Episode 1", "Plunderer", true)]
    [InlineData("Episode 12", "Black Clover", true)]
    [InlineData("Folge 3", "Black Clover", true)]
    [InlineData("S01E05", "Plunderer", true)]
    [InlineData("Plunderer", "Plunderer", true)]
    [InlineData("Plunderer (2020) - S01E01 - Episode 1", "Plunderer", true)]
    [InlineData("The Legendary Ace", "Plunderer", false)]
    [InlineData("Asta and Yuno", "Black Clover", false)]
    public void IsGenericOrBrokenEpisodeTitle_DetectsPlaceholdersAndShowTitles(string title, string showTitle, bool expected)
    {
        Assert.Equal(expected, AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(title, showTitle));
    }

    [Fact]
    public void BuildEpisodeNfo_OmitsTitleAndUnlocksWhenTitleIsGeneric()
    {
        var xml = AnimeNfoBuilder.BuildEpisodeNfo(
            "Episode 1",
            "Black Clover",
            1,
            1,
            "Real show plot here",
            null);

        Assert.DoesNotContain("<title>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<lockdata>false</lockdata>", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildEpisodeNfo_KeepsTitleAndLocksWhenTitleIsReal()
    {
        var xml = AnimeNfoBuilder.BuildEpisodeNfo(
            "Asta and Yuno",
            "Black Clover",
            1,
            1,
            "Asta and Yuno are orphans...",
            null);

        Assert.Contains("<title>Asta and Yuno</title>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<lockdata>true</lockdata>", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildMovieNfo_RejectsPlaceholderPlotAndUnlocksWithoutProviderId()
    {
        var xml = AnimeNfoBuilder.BuildMovieNfo(
            "Detective Conan Movie 27",
            "Streamed via HiAnime / Consumet HLS Gateway");

        Assert.DoesNotContain("Streamed via", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<lockdata>false</lockdata>", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildMovieNfo_WritesRuntimeYearAndKeepsUnlockedForTmdbEnrichment()
    {
        var xml = AnimeNfoBuilder.BuildMovieNfo(
            "No Game No Life: Zero",
            "Six thousand years before Sora and Shiro...",
            imdbId: "tt5914996",
            year: 2017,
            runtimeMinutes: 106);

        Assert.Contains("<plot>Six thousand years before Sora and Shiro...</plot>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<year>2017</year>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<runtime>106</runtime>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<lockdata>false</lockdata>", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SplitYearAndStripMovieNoise_CleanTitlesProperly()
    {
        var (clean, year) = ConsumetEpisodeFallbackEnricher.SplitYearFromTitle("Chillin in Another World (2024)");
        Assert.Equal("Chillin in Another World", clean);
        Assert.Equal(2024, year);

        var stripped = ConsumetEpisodeFallbackEnricher.StripMovieNumberNoise("Detective conan movie 27 the million dollar pentagram");
        Assert.Equal("Detective conan the million dollar pentagram", stripped);
    }

    [Fact]
    public void SelectBestAniListCandidate_PrefersMatchingFormatAndYear()
    {
        const string json = """
            [
              { "id": 1, "format": "TV", "startDate": { "year": 2008 }, "title": { "english": "Golgo 13", "romaji": "Golgo 13" } },
              { "id": 2, "format": "MOVIE", "startDate": { "year": 1983 }, "title": { "english": "Golgo 13: The Professional", "romaji": "Golgo 13" } }
            ]
            """;
        using var doc = JsonDocument.Parse(json);
        var bestMovie = ConsumetEpisodeFallbackEnricher.SelectBestAniListCandidate(doc.RootElement, "Golgo 13", 1983, expectMovie: true);
        Assert.True(bestMovie.HasValue);
        Assert.Equal(2, bestMovie.Value.GetProperty("id").GetInt32());

        var bestTv = ConsumetEpisodeFallbackEnricher.SelectBestAniListCandidate(doc.RootElement, "Golgo 13", null, expectMovie: false);
        Assert.True(bestTv.HasValue);
        Assert.Equal(1, bestTv.Value.GetProperty("id").GetInt32());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(fn(request));
    }

    [Fact]
    public async Task EnrichMissingEpisodesAsync_FillsTitlesAndPlotsFromTvMaze()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = new HttpClient(new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("lookup/shows?thetvdb=440897", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":73471}""", Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("shows/73471/episodes", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        [{"season":1,"number":1,"name":"A Level 2 Hero Candidate","airdate":"2024-04-08","rating":{"average":7.2},"summary":"<p>Banaza is summoned.</p>","image":{"original":"https://example.com/ep1.jpg"}}]
                        """, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var episodes = new Dictionary<int, EnrichedEpisodeMeta>();
        await ConsumetEpisodeFallbackEnricher.EnrichMissingEpisodesAsync(
            client, episodes, 1, "Chillin in Another World", null, "440897", null, null, NullLogger.Instance, ct);

        Assert.True(episodes.TryGetValue(1, out var ep1));
        Assert.Equal("A Level 2 Hero Candidate", ep1!.Title);
        Assert.Equal("Banaza is summoned.", ep1.Overview);
        Assert.Equal("2024-04-08", ep1.AirDate);
        Assert.Equal("https://example.com/ep1.jpg", ep1.ImageUrl);
    }

    [Fact]
    public void CleanupDuplicateEpisodeFiles_RemovesOnlyMatchingEpisodeDuplicates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AnimeKaiDedup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "Show - S01E01.strm"), "old");
            File.WriteAllText(Path.Combine(tempDir, "Show - S01E01.nfo"), "old");
            File.WriteAllText(Path.Combine(tempDir, "Show - S01E01 - Episode 1.strm"), "new");
            File.WriteAllText(Path.Combine(tempDir, "Show - S01E01 - Episode 1.nfo"), "new");
            File.WriteAllText(Path.Combine(tempDir, "Show - S01E10.strm"), "ep10");
            File.WriteAllText(Path.Combine(tempDir, "Show - S01E100.strm"), "ep100");

            ConsumetEpisodeFallbackEnricher.CleanupDuplicateEpisodeFiles(tempDir, 1, 1, "Show - S01E01 - Episode 1", splitMulti: false);

            Assert.False(File.Exists(Path.Combine(tempDir, "Show - S01E01.strm")));
            Assert.False(File.Exists(Path.Combine(tempDir, "Show - S01E01.nfo")));
            Assert.True(File.Exists(Path.Combine(tempDir, "Show - S01E01 - Episode 1.strm")));
            Assert.True(File.Exists(Path.Combine(tempDir, "Show - S01E10.strm")));
            Assert.True(File.Exists(Path.Combine(tempDir, "Show - S01E100.strm")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void HasRealVideoFileForEpisode_DetectsMkvWithoutFalsePositives()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AnimeKaiRealVid_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "Plunderer (2020) - S01E01 - 001 - The Legendary Ace.mkv"), "mkv");
            File.WriteAllText(Path.Combine(tempDir, "Plunderer (2020) - S01E10 - 010.mkv"), "mkv10");

            Assert.True(ConsumetEpisodeFallbackEnricher.HasRealVideoFileForEpisode(tempDir, 1, 1));
            Assert.False(ConsumetEpisodeFallbackEnricher.HasRealVideoFileForEpisode(tempDir, 1, 2));
            Assert.True(ConsumetEpisodeFallbackEnricher.HasRealVideoFileForEpisode(tempDir, 1, 10));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ComputeInlinePlacement_PlacesSpecialChronologicallyBetweenSeasons()
    {
        var regular = new List<(string AirDate, int Season, int Episode)>
        {
            ("2018-10-02", 1, 1),
            ("2019-03-19", 1, 24),
            ("2021-01-12", 2, 1),
            ("2021-09-21", 2, 24)
        };

        var between = AnimeInlineSpecialsLinker.ComputeInlinePlacement("2020-05-01", regular);
        Assert.Equal(2, between.AirsBeforeSeason);
        Assert.Equal(1, between.AirsBeforeEpisode);
        Assert.Null(between.AirsAfterSeason);

        var after = AnimeInlineSpecialsLinker.ComputeInlinePlacement("2022-11-25", regular);
        Assert.Null(after.AirsBeforeSeason);
        Assert.Equal(2, after.AirsAfterSeason);
    }

    [Fact]
    public void BuildTvShowNfo_EmitsYearAndPremieredWhenProvided()
    {
        var xml = AnimeNfoBuilder.BuildTvShowNfo(
            "Erased",
            "Satoru Fujinuma has an ability...",
            "Boku dake ga Inai Machi",
            new[] { "Mystery", "Drama" },
            "A-1 Pictures",
            null,
            "303025",
            "tt5249462",
            8.5,
            "65249",
            year: 2016);

        Assert.Contains("<year>2016</year>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<premiered>2016-01-01</premiered>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<lockdata>true</lockdata>", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildTvShowNfo_UnlocksWhenYearIsMissing()
    {
        var xml = AnimeNfoBuilder.BuildTvShowNfo(
            "Erased",
            "Satoru Fujinuma has an ability...",
            tvdbId: "303025");

        Assert.DoesNotContain("<year>", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<lockdata>false</lockdata>", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSeasonNfo_RespectsLockDataFlag()
    {
        var unlocked = AnimeNfoBuilder.BuildSeasonNfo("Specials", 0, "Specials plot", lockData: false);
        Assert.Contains("<lockdata>false</lockdata>", unlocked, StringComparison.OrdinalIgnoreCase);
    }
}
