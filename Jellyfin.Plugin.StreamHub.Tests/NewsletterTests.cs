using System;
using System.Collections.Generic;
using Jellyfin.Plugin.StreamHub.Services.Newsletter;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class NewsletterTests
{
    [Fact]
    public void BuildHtml_IncludesSourceBreakdownGermanDatesAndReleaseYears()
    {
        var movies = new List<NewsletterEntry>
        {
            new("m1", "Dune: Part Two", "Jellyfin", 2024, 8.6, new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc), "Sci-Fi epic", null, "https://jf/1"),
            new("m2", "Inception", "Emby", 2010, 8.8, new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc), "Dream heist", null, "https://jf/2")
        };
        var series = new List<NewsletterEntry>
        {
            new("s1", "Severance", "Emby", 2022, 8.7, new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc), "Lumon Industries", null, "https://jf/3")
        };

        var html = NewsletterHtmlBuilder.BuildHtml(
            movies,
            series,
            new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc),
            "https://stream.fabiseitz.de",
            12,
            new Jellyfin.Plugin.StreamHub.Configuration.PluginConfiguration { NewsletterLanguage = "de" });

        Assert.Contains("2 neue Filme", html);
        Assert.Contains("Jellyfin: 1 · Emby: 1", html);
        Assert.Contains("1 neue Serien", html);
        Assert.Contains("Jellyfin: 0 · Emby: 1", html);
        Assert.Contains("2024", html);
        Assert.Contains("2010", html);
        Assert.Contains("2022", html);
        Assert.Contains("04.12.2026", html);
        Assert.Contains("11.12.2026", html);
    }

    [Fact]
    public void GroupMovieFranchises_SummarizesCollectionWhenManyMovies()
    {
        var movies = new List<NewsletterEntry>();
        for (var i = 1; i <= 4; i++)
        {
            movies.Add(new NewsletterEntry($"hp{i}", $"Harry Potter {i}", "Emby", 2000 + i, 7.5 + i * 0.1, DateTime.UtcNow, "Magic", null, null, "Harry Potter Collection"));
        }
        var titles = new[] { "Alpha", "Bravo", "Charlie", "Delta", "Echo", "Foxtrot", "Golf", "Hotel", "India", "Juliet" };
        foreach (var t in titles)
        {
            movies.Add(new NewsletterEntry(t, t, "Jellyfin", 2024, 7.0, DateTime.UtcNow, "Plot", null, null));
        }

        var grouped = NewsletterHtmlBuilder.GroupMovieFranchises(movies);
        Assert.Contains(grouped, g => g.Title.Contains("Harry Potter Collection-Reihe (4 Filme)", StringComparison.Ordinal));
        Assert.Equal(11, grouped.Count);
    }
}
