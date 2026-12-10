using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.StreamHub.Models;
using Jellyfin.Plugin.StreamHub.Services.Recommendations;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class RecommendationServiceTests
{
    [Fact]
    public void BuildPrompts_IncludesHitsDropsAndExclusions()
    {
        var profile = new UserTasteProfile
        {
            UserId = Guid.NewGuid(),
            Username = "Fabian",
            AnalyzedLibraries = new List<string> { "Serien", "Filme" },
            CompletedHits = new List<string> { "Overlord (2015) [x5]", "Frieren (2023)" },
            DroppedEarly = new List<string> { "Tower of God (2020)" },
            AllOwnedTitles = new List<string> { "Overlord", "Frieren", "Solo Leveling" }
        };

        var dismissed = new List<DismissedTitleEntry>
        {
            new() { Title = "Code Geass", Reason = "not_interested" },
            new() { Title = "Demon Slayer", Reason = "already_seen" }
        };

        var trending = new List<string> { "Solo Leveling Season 2", "Dandadan" };

        var (systemPrompt, userPrompt) = AiRecommendationService.BuildPrompts(
            profile,
            dismissed,
            trending,
            count: 6,
            mediaType: "anime_series",
            minEpisodes: 24,
            audioPref: "en_dub",
            moodPrompt: "Epic Fantasy");

        Assert.Contains("JSON array", systemPrompt);
        Assert.Contains("Return exactly 6 recommendations", userPrompt);
        Assert.Contains("24+ episodes", userPrompt);
        Assert.Contains("en_dub", userPrompt);
        Assert.Contains("Epic Fantasy", userPrompt);
        Assert.Contains("Dandadan", userPrompt);
        Assert.Contains("Overlord (2015) [x5]", userPrompt);
        Assert.Contains("Tower of God (2020)", userPrompt);
        Assert.Contains("Code Geass (not_interested)", userPrompt);
        Assert.Contains("Solo Leveling", userPrompt);
    }

    [Fact]
    public void ParseRecommendations_HandlesMarkdownFences()
    {
        var raw = """
            ```json
            [
              {
                "title": "Vinland Saga",
                "year": 2019,
                "mediaType": "series",
                "episodeCount": 48,
                "audioInfo": "EN Dub available",
                "reason": "Epic worldbuilding and strong story from episode 1.",
                "genres": ["Action", "Adventure", "Drama"]
              }
            ]
            ```
            """;

        var items = AiRecommendationService.ParseRecommendations(raw);
        Assert.Single(items);
        Assert.Equal("Vinland Saga", items[0].Title);
        Assert.Equal(48, items[0].EpisodeCount);
        Assert.Equal("vinland-saga", items[0].Slug);
    }

    [Fact]
    public void DismissalStore_PersistsDeduplicatesAndRemoves()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"animekai_dismissals_{Guid.NewGuid():N}.json");
        try
        {
            var userId = Guid.NewGuid();
            var store = new RecommendationDismissalStore(tempFile);
            store.AddDismissal(userId, "Code Geass", "not_interested");
            store.AddDismissal(userId, "code geass", "already_seen");
            store.AddDismissal(userId, "Demon Slayer", "already_seen");

            var reloaded = new RecommendationDismissalStore(tempFile);
            var list = reloaded.GetDismissed(userId);
            Assert.Equal(2, list.Count);

            Assert.True(reloaded.RemoveDismissal(userId, "Code Geass"));
            Assert.Single(reloaded.GetDismissed(userId));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void PassesFilters_EnforcesSuggestArrParityConstraints()
    {
        var config = new Jellyfin.Plugin.StreamHub.Configuration.PluginConfiguration
        {
            RecommendationMinRating = 7.5,
            RecommendationMinVoteCount = 200,
            RecommendationMinYear = 2010,
            RecommendationMaxYear = 2025,
            RecommendationExcludedGenres = "Reality,Talk",
            RecommendationExcludedLanguages = "hi",
            RecommendationMaxRuntimeMinutes = 180
        };
        var req = new RecommendationRequest { UserId = Guid.NewGuid() };

        var passing = new RecommendationItem
        {
            Title = "Chernobyl",
            Year = 2019,
            Rating = 9.3,
            VoteCount = 5000,
            OriginalLanguage = "en",
            RuntimeMinutes = 60,
            Genres = new List<string> { "Drama", "History" }
        };
        Assert.True(AiRecommendationService.PassesFilters(passing, req, config));

        var lowRating = new RecommendationItem { Title = "Bad Show", Year = 2020, Rating = 6.2, VoteCount = 500 };
        Assert.False(AiRecommendationService.PassesFilters(lowRating, req, config));

        var excludedLang = new RecommendationItem { Title = "Hindi Film", Year = 2020, Rating = 8.5, VoteCount = 500, OriginalLanguage = "hi" };
        Assert.False(AiRecommendationService.PassesFilters(excludedLang, req, config));

        var excludedGenre = new RecommendationItem { Title = "Talk Show", Year = 2020, Rating = 8.5, VoteCount = 500, Genres = new List<string> { "Talk" } };
        Assert.False(AiRecommendationService.PassesFilters(excludedGenre, req, config));

        var missingYear = new RecommendationItem { Title = "Unknown Year Show", Year = null, Rating = 8.5, VoteCount = 500 };
        Assert.False(AiRecommendationService.PassesFilters(missingYear, req, config));

        var tooOld = new RecommendationItem { Title = "Mad Bull 34", Year = 1990, Rating = 8.5, VoteCount = 500 };
        Assert.False(AiRecommendationService.PassesFilters(tooOld, req, config));
    }

    [Theory]
    [InlineData("Mad bull 34 75efc", "Mad bull 34")]
    [InlineData("Elf 17 b0061", "Elf 17")]
    [InlineData("Robot taekwon v 84 43e31", "Robot taekwon v 84")]
    [InlineData("Faced", "Faced")]
    public void StripCrypticHexSuffix_StripsTrailingHexHashesOnly(string input, string expected)
    {
        Assert.Equal(expected, Jellyfin.Plugin.StreamHub.Providers.Consumet.ConsumetStreamProvider.StripCrypticHexSuffix(input));
    }
}
