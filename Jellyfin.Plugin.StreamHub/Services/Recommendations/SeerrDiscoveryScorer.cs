using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Models;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services.Recommendations;

/// <summary>
/// Scored Seerr/TMDb/Jikan candidate with seed provenance.
/// </summary>
public sealed class ScoredDiscoveryCandidate
{
    public required AnimeDiscoverItem Item { get; init; }
    public double Score { get; set; }
    public HashSet<string> MatchedSeeds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool FromSeedRecommendation { get; set; }
}

/// <summary>
/// Fetches, scores, and selects Seerr/TMDb/Jikan discovery candidates with per-type quotas.
/// </summary>
public sealed class SeerrDiscoveryScorer
{
    private readonly SeerrBridgeService _seerrBridge;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;

    public SeerrDiscoveryScorer(
        SeerrBridgeService seerrBridge,
        IHttpClientFactory httpClientFactory,
        ILogger logger)
    {
        _seerrBridge = seerrBridge;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<List<ScoredDiscoveryCandidate>> FetchCandidatesAsync(
        UserTasteProfile profile,
        string mediaScope,
        bool includeMovies,
        bool includeSeries,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var byKey = new Dictionary<string, ScoredDiscoveryCandidate>(StringComparer.OrdinalIgnoreCase);
        var animeOnly = mediaScope is "anime_series" or "anime_movies" or "anime_mix";
        var includeAnime = mediaScope is "mix_all" or "anime_series" or "anime_movies" or "anime_mix" or "mix";

        void AddCandidate(AnimeDiscoverItem item, double baseBonus, string? seedTitle = null, bool isRec = false)
        {
            if (string.IsNullOrWhiteSpace(item.Title) || item.AlreadyInSeerr)
            {
                return;
            }

            if (animeOnly && !string.Equals(item.OriginalLanguage, "ja", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Source, "jikan", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Source, "consumet", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var key = $"{(string.Equals(item.MediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "tv")}:{AiRecommendationService.NormalizeTitleKey(item.Title)}";
            if (!byKey.TryGetValue(key, out var entry))
            {
                var quality = ((item.Rating ?? 0) * 5.0) + (Math.Log10(Math.Max(1, item.VoteCount ?? 1)) * 4.0);
                entry = new ScoredDiscoveryCandidate
                {
                    Item = item,
                    Score = quality + baseBonus,
                    FromSeedRecommendation = isRec
                };
                byKey[key] = entry;
            }
            else
            {
                entry.Score += Math.Max(10.0, baseBonus * 0.5);
                if (isRec)
                {
                    entry.FromSeedRecommendation = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(seedTitle))
            {
                entry.MatchedSeeds.Add(seedTitle);
            }
        }

        if (config.RecommendationIncludeTmdbSimilar && profile.SeedTmdbItems.Count > 0)
        {
            var movieSeeds = includeMovies
                ? profile.SeedTmdbItems.Where(s => string.Equals(s.MediaType, "movie", StringComparison.OrdinalIgnoreCase)).Take(5)
                : Enumerable.Empty<(int TmdbId, string MediaType, string Title)>();
            var tvSeeds = includeSeries
                ? profile.SeedTmdbItems.Where(s => !string.Equals(s.MediaType, "movie", StringComparison.OrdinalIgnoreCase)).Take(5)
                : Enumerable.Empty<(int TmdbId, string MediaType, string Title)>();

            var seedTasks = movieSeeds.Concat(tvSeeds).Select(async seed =>
            {
                try
                {
                    var recs = await _seerrBridge.GetRecommendationsAsync(seed.TmdbId, seed.MediaType, config, cancellationToken).ConfigureAwait(false);
                    var sim = await _seerrBridge.GetSimilarAsync(seed.TmdbId, seed.MediaType, config, cancellationToken).ConfigureAwait(false);
                    return (seed.Title, recs, sim);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Seerr seed fetch failed for {Title}", seed.Title);
                    return (seed.Title, recs: (IReadOnlyList<AnimeDiscoverItem>)Array.Empty<AnimeDiscoverItem>(), sim: (IReadOnlyList<AnimeDiscoverItem>)Array.Empty<AnimeDiscoverItem>());
                }
            });

            foreach (var res in await Task.WhenAll(seedTasks).ConfigureAwait(false))
            {
                foreach (var r in res.recs)
                {
                    AddCandidate(r, 35.0, res.Title, isRec: true);
                }

                foreach (var s in res.sim)
                {
                    AddCandidate(s, 20.0, res.Title, isRec: false);
                }
            }
        }

        if (includeMovies && mediaScope is not "anime_movies")
        {
            foreach (var page in new[] { 1, 2 })
            {
                foreach (var m in await _seerrBridge.DiscoverMediaAsync("movie", config, cancellationToken, page).ConfigureAwait(false))
                {
                    AddCandidate(m, 0.0);
                }
            }
        }

        if (includeSeries && mediaScope is not "anime_series")
        {
            foreach (var page in new[] { 1, 2 })
            {
                foreach (var t in await _seerrBridge.DiscoverMediaAsync("tv", config, cancellationToken, page).ConfigureAwait(false))
                {
                    AddCandidate(t, 0.0);
                }
            }
        }

        if (includeAnime)
        {
            await FetchAnimeCandidatesAsync(AddCandidate, config, cancellationToken).ConfigureAwait(false);
        }

        return byKey.Values.OrderByDescending(c => c.Score).ToList();
    }

    private async Task FetchAnimeCandidatesAsync(
        Action<AnimeDiscoverItem, double, string?, bool> addCandidate,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var jikanAdded = false;
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(25);
            using var resp = await client.GetAsync("https://api.jikan.moe/v4/top/anime?filter=airing&limit=20", cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in data.EnumerateArray())
                    {
                        var title = el.TryGetProperty("title_english", out var te) && te.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(te.GetString())
                            ? te.GetString()!
                            : (el.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty);
                        if (string.IsNullOrWhiteSpace(title))
                        {
                            continue;
                        }

                        var malId = el.TryGetProperty("mal_id", out var idEl) ? idEl.GetInt32().ToString(CultureInfo.InvariantCulture) : title;
                        double? score = el.TryGetProperty("score", out var sc) && sc.ValueKind == JsonValueKind.Number ? sc.GetDouble() : null;
                        int? year = el.TryGetProperty("year", out var yr) && yr.ValueKind == JsonValueKind.Number ? yr.GetInt32() : null;
                        string? synopsis = el.TryGetProperty("synopsis", out var syn) && syn.ValueKind == JsonValueKind.String ? syn.GetString() : null;
                        addCandidate(new AnimeDiscoverItem(malId, title, synopsis, null, score, year, "jikan", SeerrBridgeService.ToSlug(title), MediaType: "tv", OriginalLanguage: "ja"), 5.0, null, false);
                        jikanAdded = true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Jikan trending anime fetch failed.");
        }

        if (!jikanAdded)
        {
            try
            {
                var discovered = await _seerrBridge.DiscoverAnimeAsync(null, config, cancellationToken).ConfigureAwait(false);
                foreach (var d in discovered.Where(d => !d.AlreadyInSeerr && string.Equals(d.OriginalLanguage, "ja", StringComparison.OrdinalIgnoreCase)))
                {
                    addCandidate(d, 5.0, null, false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Seerr/Jikan trending discovery failed.");
            }
        }

        if (!string.IsNullOrWhiteSpace(config.ConsumetApiUrl) && !config.ConsumetApiUrl.Contains("api.consumet.org", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var baseUrl = config.ConsumetApiUrl.TrimEnd('/') + "/";
                var provider = string.IsNullOrWhiteSpace(config.ConsumetProvider) ? "gogoanime" : config.ConsumetProvider.ToLowerInvariant();
                var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(15);
                var slugs = await ConsumetTrendingHelper.FetchTrendingSlugsAsync(
                    client,
                    baseUrl,
                    provider,
                    config.ConsumetTrendingFeed,
                    Math.Clamp(config.ConsumetTrendingLimit, 5, 25),
                    _logger,
                    cancellationToken).ConfigureAwait(false);

                foreach (var slug in slugs)
                {
                    var cleanSlug = System.Text.RegularExpressions.Regex.Replace(
                        slug,
                        @"(?:-(?=[0-9a-f]*\d)[0-9a-f]{5})?(?:-\d+)?$",
                        string.Empty,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var readable = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(cleanSlug.Replace('-', ' ').Trim());
                    if (!string.IsNullOrWhiteSpace(readable))
                    {
                        addCandidate(new AnimeDiscoverItem(slug, readable, null, null, null, null, "consumet", slug), 0.0, null, false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Consumet trending slug fetch failed.");
            }
        }
    }

    public static List<RecommendationItem> SelectFallbackItems(
        IReadOnlyList<ScoredDiscoveryCandidate> candidates,
        HashSet<string> excludedSet,
        HashSet<string>? alreadySelected,
        RecommendationRequest request,
        PluginConfiguration config,
        int targetMovies,
        int targetSeries,
        int totalCount)
    {
        var items = new List<RecommendationItem>();
        var moviesAdded = 0;
        var seriesAdded = 0;
        var hasExplicitQuotas = request.MovieCount.HasValue || request.SeriesCount.HasValue;

        foreach (var scored in candidates.OrderByDescending(c => c.Score))
        {
            if (items.Count >= totalCount)
            {
                break;
            }

            var c = scored.Item;
            if (string.IsNullOrWhiteSpace(c.Title) ||
                AiRecommendationService.IsTitleExcluded(c.Title, excludedSet) ||
                (alreadySelected != null && alreadySelected.Contains(c.Title.Trim())))
            {
                continue;
            }

            var itemType = string.Equals(c.MediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "series";
            if (hasExplicitQuotas)
            {
                if (itemType == "movie" && moviesAdded >= targetMovies)
                {
                    continue;
                }
                if (itemType == "series" && seriesAdded >= targetSeries)
                {
                    continue;
                }
            }
            else if (string.Equals(request.MediaType, "mix_all", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(request.MediaType, "anime_mix", StringComparison.OrdinalIgnoreCase))
            {
                var half = Math.Max(1, totalCount / 2);
                if (itemType == "movie" && moviesAdded >= half && seriesAdded < totalCount - half)
                {
                    continue;
                }
                if (itemType == "series" && seriesAdded >= (totalCount - half) && moviesAdded < half)
                {
                    continue;
                }
            }

            var isAnime = (c.GenreIds != null && c.GenreIds.Contains(16)) ||
                          string.Equals(c.Source, "jikan", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(c.Source, "consumet", StringComparison.OrdinalIgnoreCase);

            var reasonPrefix = scored.MatchedSeeds.Count > 0
                ? $"Because you liked {string.Join(", ", scored.MatchedSeeds.Take(2))}"
                : $"Top {c.Source} match";
            var ratingNote = c.Rating.HasValue
                ? $" (TMDb ★ {c.Rating.Value:F1}{(c.VoteCount.HasValue ? $", {c.VoteCount.Value} votes" : string.Empty)})"
                : string.Empty;
            var overview = string.IsNullOrWhiteSpace(c.Overview)
                ? string.Empty
                : $" — {(c.Overview.Length > 140 ? c.Overview[..140] + "..." : c.Overview)}";

            var item = new RecommendationItem
            {
                Title = c.Title,
                Year = c.Year,
                MediaType = itemType,
                AudioInfo = isAnime ? "Anime / Stream" : "TMDb / Seerr",
                Reason = $"{reasonPrefix}{ratingNote}{overview}",
                PosterUrl = c.PosterUrl,
                Rating = c.Rating,
                VoteCount = c.VoteCount,
                OriginalLanguage = c.OriginalLanguage,
                Genres = AiRecommendationService.MapTmdbGenreIds(c.GenreIds),
                IsAnime = isAnime,
                MetadataSource = c.Source,
                TmdbId = string.Equals(c.Source, "seerr", StringComparison.OrdinalIgnoreCase) && int.TryParse(c.Id, out var id) ? id : null,
                Slug = string.IsNullOrWhiteSpace(c.Slug) ? SeerrBridgeService.ToSlug(c.Title) : c.Slug
            };

            if (!AiRecommendationService.PassesFilters(item, request, config))
            {
                continue;
            }

            items.Add(item);
            if (itemType == "movie")
            {
                moviesAdded++;
            }
            else
            {
                seriesAdded++;
            }
        }

        return items;
    }
}
