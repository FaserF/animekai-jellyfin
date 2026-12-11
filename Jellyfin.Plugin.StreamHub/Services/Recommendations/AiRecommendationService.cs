using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Models;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services.Recommendations;

/// <summary>
/// Orchestrates unified AI + Trending recommendations using OmniRoute (optional),
/// user taste analysis, dismissal exclusions, Seerr/Jikan/Consumet discovery, and auto-provisioning.
/// </summary>
public class AiRecommendationService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly UserTasteProfileService _tasteService;
    private readonly RecommendationDismissalStore _dismissalStore;
    private readonly OmniRouteChatClient _chatClient;
    private readonly SeerrBridgeService _seerrBridge;
    private readonly StreamRequestService _requestService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AiRecommendationService> _logger;

    private readonly SeerrDiscoveryScorer _discoveryScorer;

    /// <summary>
    /// Initializes a new instance of the <see cref="AiRecommendationService"/> class.
    /// </summary>
    public AiRecommendationService(
        UserTasteProfileService tasteService,
        RecommendationDismissalStore dismissalStore,
        OmniRouteChatClient chatClient,
        SeerrBridgeService seerrBridge,
        StreamRequestService requestService,
        IHttpClientFactory httpClientFactory,
        ILogger<AiRecommendationService> logger)
    {
        _tasteService = tasteService;
        _dismissalStore = dismissalStore;
        _chatClient = chatClient;
        _seerrBridge = seerrBridge;
        _requestService = requestService;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _discoveryScorer = new SeerrDiscoveryScorer(seerrBridge, httpClientFactory, logger);
    }

    /// <summary>
    /// Generates enriched, personalized recommendations (AI + optional Trending context, with Trending fallback when AI is disabled/unavailable).
    /// </summary>
    public async Task<RecommendationResponse> GenerateAsync(
        RecommendationRequest request,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        var (targetMovies, targetSeries, count) = ResolveQuotas(request, config);
        var minEpisodes = request.MinEpisodes > 0 ? request.MinEpisodes : config.RecommendationDefaultMinEpisodes;
        var audioPref = string.IsNullOrWhiteSpace(request.AudioPreference) ? config.RecommendationDefaultLanguage : request.AudioPreference;
        var mediaType = ResolveMediaType(request, config, targetMovies, targetSeries);
        request.MediaType = mediaType;

        var source = (request.Source ?? string.Empty).Trim().ToLowerInvariant();
        var useAi = source switch
        {
            "seerr" => false,
            "ai" => true,
            _ => config.EnableAiRecommendations
        };
        var allowDiscoveryFallback = source != "ai";

        var profile = _tasteService.BuildProfile(request.UserId, request.LibraryIds, config);
        var dismissed = _dismissalStore.GetDismissed(request.UserId);

        var excludedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "pokemon",
            "pokémon"
        };
        foreach (var raw in profile.AllOwnedTitles.Concat(dismissed.Select(d => d.Title)))
        {
            AddExclusionKeys(excludedSet, raw);
        }

        if (!string.IsNullOrWhiteSpace(config.ConsumetSubscribedShows))
        {
            foreach (var slug in config.ConsumetSubscribedShows.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var readable = System.Text.RegularExpressions.Regex.Replace(slug, @"-\d+$", string.Empty).Replace('-', ' ').Trim();
                AddExclusionKeys(excludedSet, readable);
            }
        }

        if (!string.IsNullOrWhiteSpace(config.ConsumetExcludedShows))
        {
            foreach (var excludedToken in config.ConsumetExcludedShows.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var readable = System.Text.RegularExpressions.Regex.Replace(excludedToken, @"-(?=[0-9a-f]*\d)[0-9a-f]{5}(?:-\d+)?$|-\d+$", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    .Replace('-', ' ')
                    .Trim();
                AddExclusionKeys(excludedSet, readable);
            }
        }

        var includeMovies = mediaType is "mix_all" or "movies" or "anime_movies" or "anime_mix" || targetMovies > 0;
        var includeSeries = mediaType is "mix_all" or "series" or "anime_series" or "anime_mix" or "mix" || targetSeries > 0;

        var scoredCandidates = !useAi || config.RecommendationIncludeTrendingContext || config.RecommendationIncludeTmdbSimilar
            ? await _discoveryScorer.FetchCandidatesAsync(profile, mediaType, includeMovies, includeSeries, config, cancellationToken).ConfigureAwait(false)
            : new List<ScoredDiscoveryCandidate>();

        List<RecommendationItem> items;
        string modelUsed;

        if (useAi)
        {
            try
            {
                var (systemPrompt, userPrompt) = BuildPrompts(
                    profile,
                    dismissed,
                    scoredCandidates.Select(t => t.Item.Title).ToList(),
                    Math.Min(count + 5, 25),
                    mediaType,
                    minEpisodes,
                    audioPref,
                    request.MoodPrompt,
                    request.MinYear ?? config.RecommendationMinYear,
                    request.MovieCount.HasValue || request.SeriesCount.HasValue ? targetMovies : null,
                    request.MovieCount.HasValue || request.SeriesCount.HasValue ? targetSeries : null);

                var rawContent = await _chatClient.CompleteAsync(config, systemPrompt, userPrompt, cancellationToken).ConfigureAwait(false);
                var parsedItems = ParseRecommendations(rawContent)
                    .Where(item => !string.IsNullOrWhiteSpace(item.Title) && !IsTitleExcluded(item.Title, excludedSet))
                    .Take(count * 2)
                    .ToList();
                modelUsed = string.IsNullOrWhiteSpace(config.OmniRouteModel) ? "chat-cascade" : config.OmniRouteModel;

                var enrichTasks = parsedItems.Select(item => EnrichItemAsync(item, mediaType, config, cancellationToken)).ToList();
                await Task.WhenAll(enrichTasks).ConfigureAwait(false);

                var filtered = parsedItems.Where(item => PassesFilters(item, request, config)).ToList();
                items = SelectWithQuotas(filtered, request, targetMovies, targetSeries, count);

                // Top up with TMDb/Seerr Similar & Discover if AI returned fewer passing items
                if (allowDiscoveryFallback && items.Count < count && scoredCandidates.Count > 0)
                {
                    var existing = new HashSet<string>(items.Select(i => i.Title), StringComparer.OrdinalIgnoreCase);
                    var remMovies = Math.Max(0, targetMovies - items.Count(i => string.Equals(i.MediaType, "movie", StringComparison.OrdinalIgnoreCase)));
                    var remSeries = Math.Max(0, targetSeries - items.Count(i => !string.Equals(i.MediaType, "movie", StringComparison.OrdinalIgnoreCase)));
                    var fallback = SeerrDiscoveryScorer.SelectFallbackItems(
                        scoredCandidates,
                        excludedSet,
                        existing,
                        request,
                        config,
                        remMovies,
                        remSeries,
                        count - items.Count);
                    items.AddRange(fallback);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "OmniRoute AI recommendation failed; falling back to TMDb/Seerr discovery.");
                if (scoredCandidates.Count == 0)
                {
                    scoredCandidates = await _discoveryScorer.FetchCandidatesAsync(profile, mediaType, includeMovies, includeSeries, config, cancellationToken).ConfigureAwait(false);
                }

                items = SeerrDiscoveryScorer.SelectFallbackItems(scoredCandidates, excludedSet, null, request, config, targetMovies, targetSeries, count);
                modelUsed = "tmdb-seerr-fallback";
            }
        }
        else
        {
            items = SeerrDiscoveryScorer.SelectFallbackItems(scoredCandidates, excludedSet, null, request, config, targetMovies, targetSeries, count);
            modelUsed = source == "seerr" ? "tmdb-seerr" : "tmdb-seerr-only (AI disabled)";
        }

        return new RecommendationResponse
        {
            UserId = profile.UserId,
            Username = profile.Username,
            AnalyzedLibraries = profile.AnalyzedLibraries,
            Items = items,
            ModelUsed = modelUsed,
            GeneratedAtUtc = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Automatically provisions top AI/TMDb/Seerr recommendations for configured target users according to
    /// <see cref="PluginConfiguration.AutoRecommendDeliveryMode"/> and <see cref="PluginConfiguration.AutoRecommendDryRun"/>.
    /// </summary>
    public async Task<int> RunAutoProvisionAsync(PluginConfiguration config, CancellationToken cancellationToken = default)
    {
        if (!config.EnableAutoRecommendProvisioning)
        {
            return 0;
        }

        var allUsers = _tasteService.GetUsersWithLibraries(config);
        if (allUsers.Count == 0)
        {
            _logger.LogInformation("Auto-recommend skipped: no Jellyfin users found.");
            return 0;
        }

        var targetUsers = ResolveTargetUsers(allUsers, config);
        var count = Math.Clamp(config.AutoRecommendCount, 1, 20);
        var mediaScope = string.IsNullOrWhiteSpace(config.RecommendationDefaultMediaType) ? "mix_all" : config.RecommendationDefaultMediaType;
        var deliveryMode = (config.AutoRecommendDeliveryMode ?? "auto").Trim().ToLowerInvariant();
        var totalProvisioned = 0;

        foreach (var targetUserId in targetUsers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await GenerateAsync(new RecommendationRequest
            {
                UserId = targetUserId,
                Count = count,
                MediaType = mediaScope,
                MinEpisodes = config.RecommendationDefaultMinEpisodes,
                AudioPreference = config.RecommendationDefaultLanguage,
                DryRun = config.AutoRecommendDryRun
            }, config, cancellationToken).ConfigureAwait(false);

            if (config.AutoRecommendDryRun)
            {
                _logger.LogInformation(
                    "Auto-recommend DRY RUN for {User}: {Count} candidates -> {Titles}",
                    response.Username,
                    response.Items.Count,
                    string.Join(", ", response.Items.Select(i => i.Title)));
                continue;
            }

            var provisioned = 0;
            foreach (var item in response.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var useSeerr = deliveryMode is "seerr" or "both" || (deliveryMode == "auto" && !item.IsAnime);
                    var useInternal = deliveryMode is "internal" or "both" || (deliveryMode == "auto" && item.IsAnime);

                    if (useSeerr && item.TmdbId.HasValue)
                    {
                        await _seerrBridge.RequestMediaAsync(item.Title, item.TmdbId.Value, item.MediaType, config, cancellationToken).ConfigureAwait(false);
                    }

                    if (useInternal)
                    {
                        await _requestService.SubmitRequestAsync(item.Title, item.Slug, deliveryMode == "both" ? item.TmdbId : null, response.Username, cancellationToken).ConfigureAwait(false);
                    }

                    _dismissalStore.AddDismissal(targetUserId, item.Title, "auto_requested");
                    provisioned++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Auto-provision failed for recommended title {Title}", item.Title);
                }
            }

            totalProvisioned += provisioned;
            _logger.LogInformation("Auto-recommend provisioned {Count} titles for {User} via mode {Mode}.", provisioned, response.Username, deliveryMode);
        }

        return totalProvisioned;
    }

    private static List<Guid> ResolveTargetUsers(List<RecommendationUserInfo> allUsers, PluginConfiguration config)
    {
        var raw = config.AutoRecommendTargetUserIds?.Trim();
        if (string.Equals(raw, "*", StringComparison.Ordinal))
        {
            return allUsers.Select(u => u.Id).ToList();
        }

        if (!string.IsNullOrWhiteSpace(raw))
        {
            var parsed = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .Distinct()
                .ToList();
            if (parsed.Count > 0)
            {
                return parsed;
            }
        }

        if (Guid.TryParse(config.AutoRecommendTargetUserId, out var singleId) && singleId != Guid.Empty)
        {
            return new List<Guid> { singleId };
        }

        return new List<Guid> { allUsers[0].Id };
    }

    /// <summary>
    /// Builds the system and user prompts for OmniRoute.
    /// </summary>
    public static (string SystemPrompt, string UserPrompt) BuildPrompts(
        UserTasteProfile profile,
        IReadOnlyList<DismissedTitleEntry> dismissed,
        IReadOnlyList<string> trendingTitles,
        int count,
        string mediaType,
        int minEpisodes,
        string audioPref,
        string? moodPrompt,
        int minYear = 0,
        int? movieQuota = null,
        int? seriesQuota = null)
    {
        var systemPrompt =
            "You are an expert film, TV series, and anime curator. Analyze the user's Jellyfin watch history and return ONLY a valid JSON array of objects (no markdown prose outside JSON). " +
            "Each object must have: title (string), year (int), mediaType (\"series\" or \"movie\"), episodeCount (int or null for movies), audioInfo (string), reason (string, concise 1-2 sentences referencing their taste), genres (string array). " +
            "NEVER recommend any title from the owned or dismissed exclusion lists (including spin-offs, fan-edits like 'Kai', or alternate titles of owned franchises). Prioritize strong storytelling from episode 1 and high production value.";

        var sb = new StringBuilder();
        sb.AppendLine($"Return exactly {count} recommendations for user '{profile.Username}'.");
        sb.AppendLine($"Media type filter: {mediaType}.");
        if (movieQuota.HasValue || seriesQuota.HasValue)
        {
            sb.AppendLine($"STRICT QUOTA: Return {movieQuota ?? 0} movies (mediaType=\"movie\") and {seriesQuota ?? 0} series (mediaType=\"series\").");
        }
        else if (string.Equals(mediaType, "mix_all", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("IMPORTANT: Provide a balanced mix of Live-Action TV Series, Live-Action Movies, and Anime (at least 40% non-anime Live-Action if available) matching the user's taste for gripping storytelling and high production value.");
        }

        if (mediaType != "anime_movies" && mediaType != "movies")
        {
            sb.AppendLine($"Minimum episodes for series: {minEpisodes}+ episodes (unless it is a prestige miniseries or high-craft completed series).");
        }

        if (minYear > 0)
        {
            sb.AppendLine($"Minimum release year: {minYear} or newer (do NOT recommend anything released before {minYear}).");
        }

        sb.AppendLine($"Audio/Dub preference: {audioPref} (ensure recommended titles actually have this audio track available).");
        if (!string.IsNullOrWhiteSpace(moodPrompt))
        {
            sb.AppendLine($"Additional user mood/request: {moodPrompt.Trim()}");
        }

        sb.AppendLine();
        sb.AppendLine("Completed / Rewatched / Favorite hits:");
        sb.AppendLine(profile.CompletedHits.Count > 0 ? string.Join(", ", profile.CompletedHits) : "(none)");

        if (profile.DroppedEarly.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Started & dropped early (avoid similar pacing/flaws):");
            sb.AppendLine(string.Join(", ", profile.DroppedEarly));
        }

        if (trendingTitles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Currently Trending / Top-Airing candidates (prefer strong matches from this pool if they fit the user's taste, otherwise pick better classics):");
            sb.AppendLine(string.Join(", ", trendingTitles.Take(25)));
        }

        if (dismissed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("EXCLUSION LIST - Already seen / dismissed by user (NEVER recommend):");
            sb.AppendLine(string.Join(", ", dismissed.Select(d => $"{d.Title} ({d.Reason})")));
        }

        if (profile.AllOwnedTitles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("EXCLUSION LIST - Already owned in Jellyfin (NEVER recommend):");
            sb.AppendLine(string.Join(", ", profile.AllOwnedTitles.Take(250)));
        }

        return (systemPrompt, sb.ToString());
    }

    /// <summary>
    /// Parses a JSON array of recommendations from LLM output, tolerating markdown code fences.
    /// </summary>
    public static List<RecommendationItem> ParseRecommendations(string rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return new List<RecommendationItem>();
        }

        var trimmed = rawContent.Trim();
        var startIdx = trimmed.IndexOf('[');
        var endIdx = trimmed.LastIndexOf(']');
        if (startIdx < 0 || endIdx <= startIdx)
        {
            return new List<RecommendationItem>();
        }

        var jsonSlice = trimmed.Substring(startIdx, endIdx - startIdx + 1);
        var items = JsonSerializer.Deserialize<List<RecommendationItem>>(jsonSlice, JsonOptions) ?? new List<RecommendationItem>();
        foreach (var item in items)
        {
            item.Slug = SeerrBridgeService.ToSlug(item.Title);
        }

        return items;
    }

    /// <summary>
    /// Evaluates whether a recommendation item passes SuggestArr-parity quality, year, genre, language, and runtime filters.
    /// </summary>
    public static bool PassesFilters(RecommendationItem item, RecommendationRequest request, PluginConfiguration config)
    {
        var scope = (request.MediaType ?? string.Empty).Trim().ToLowerInvariant();
        var itemType = string.Equals(item.MediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "series";
        if (scope is "movies" or "anime_movies" && itemType != "movie")
        {
            return false;
        }

        if (scope is "series" or "anime_series" && itemType != "series")
        {
            return false;
        }

        if (scope is "anime_movies" or "anime_series" or "anime_mix" && !item.IsAnime &&
            !string.Equals(item.OriginalLanguage, "ja", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var minRating = request.MinRating ?? config.RecommendationMinRating;
        if (minRating > 0 && item.Rating.HasValue && item.Rating.Value < minRating)
        {
            return false;
        }

        var minVotes = request.MinVoteCount ?? config.RecommendationMinVoteCount;
        if (minVotes > 0 && item.VoteCount.HasValue && item.VoteCount.Value < minVotes)
        {
            return false;
        }

        var minYear = request.MinYear ?? config.RecommendationMinYear;
        if (minYear > 0 && (!item.Year.HasValue || item.Year.Value < minYear))
        {
            return false;
        }

        var maxYear = request.MaxYear ?? config.RecommendationMaxYear;
        if (maxYear > 0 && item.Year.HasValue && item.Year.Value > maxYear)
        {
            return false;
        }

        if (config.RecommendationMaxRuntimeMinutes > 0 && item.RuntimeMinutes.HasValue && item.RuntimeMinutes.Value > config.RecommendationMaxRuntimeMinutes)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(config.RecommendationExcludedLanguages) && !string.IsNullOrWhiteSpace(item.OriginalLanguage))
        {
            var excludedLangs = config.RecommendationExcludedLanguages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (excludedLangs.Any(l => string.Equals(l, item.OriginalLanguage, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(config.RecommendationExcludedGenres) && item.Genres.Count > 0)
        {
            var excludedGenres = config.RecommendationExcludedGenres.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (item.Genres.Any(g => excludedGenres.Any(eg => g.Contains(eg, StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }
        }

        return true;
    }

    private static (int TargetMovies, int TargetSeries, int TotalCount) ResolveQuotas(RecommendationRequest request, PluginConfiguration config)
    {
        if (request.MovieCount.HasValue || request.SeriesCount.HasValue)
        {
            var movies = Math.Clamp(request.MovieCount ?? 0, 0, 20);
            var series = Math.Clamp(request.SeriesCount ?? 0, 0, 20);
            var total = Math.Clamp(movies + series, 1, 20);
            return (movies, series, total);
        }

        var count = Math.Clamp(request.Count > 0 ? request.Count : config.RecommendationDefaultCount, 1, 20);
        return (count, count, count);
    }

    private static string ResolveMediaType(RecommendationRequest request, PluginConfiguration config, int targetMovies, int targetSeries)
    {
        if (request.MovieCount.HasValue || request.SeriesCount.HasValue)
        {
            if (targetMovies > 0 && targetSeries == 0)
            {
                return string.Equals(request.MediaType, "anime_movies", StringComparison.OrdinalIgnoreCase) ? "anime_movies" : "movies";
            }

            if (targetSeries > 0 && targetMovies == 0)
            {
                return string.Equals(request.MediaType, "anime_series", StringComparison.OrdinalIgnoreCase) ? "anime_series" : "series";
            }

            if (!string.IsNullOrWhiteSpace(request.MediaType))
            {
                return request.MediaType.Trim().ToLowerInvariant();
            }

            return "mix_all";
        }

        return string.IsNullOrWhiteSpace(request.MediaType)
            ? (string.IsNullOrWhiteSpace(config.RecommendationDefaultMediaType) ? "mix_all" : config.RecommendationDefaultMediaType)
            : request.MediaType.Trim().ToLowerInvariant();
    }

    private static List<RecommendationItem> SelectWithQuotas(
        List<RecommendationItem> candidates,
        RecommendationRequest request,
        int targetMovies,
        int targetSeries,
        int totalCount)
    {
        if (!request.MovieCount.HasValue && !request.SeriesCount.HasValue)
        {
            return candidates.Take(totalCount).ToList();
        }

        var selected = new List<RecommendationItem>();
        var moviesAdded = 0;
        var seriesAdded = 0;
        foreach (var item in candidates)
        {
            if (selected.Count >= totalCount)
            {
                break;
            }

            var isMovie = string.Equals(item.MediaType, "movie", StringComparison.OrdinalIgnoreCase);
            if (isMovie && moviesAdded < targetMovies)
            {
                selected.Add(item);
                moviesAdded++;
            }
            else if (!isMovie && seriesAdded < targetSeries)
            {
                selected.Add(item);
                seriesAdded++;
            }
        }

        return selected;
    }

    /// <summary>
    /// Normalizes a title for fuzzy owned/dismissed matching (strips trailing year and punctuation).
    /// </summary>
    internal static List<string> MapTmdbGenreIds(IReadOnlyList<int>? genreIds)
    {
        if (genreIds == null || genreIds.Count == 0)
        {
            return new List<string>();
        }

        var list = new List<string>();
        foreach (var id in genreIds)
        {
            var name = id switch
            {
                16 => "Animation",
                10751 => "Family",
                10762 => "Kids",
                10763 => "News",
                10764 => "Reality",
                10766 => "Soap",
                10767 => "Talk",
                _ => null
            };
            if (name != null)
            {
                list.Add(name);
            }
        }

        return list;
    }

    public static string NormalizeTitleKey(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var noYear = System.Text.RegularExpressions.Regex.Replace(title, @"\(\d{4}\)", string.Empty);
        var alnum = System.Text.RegularExpressions.Regex.Replace(noYear.ToLowerInvariant(), @"[^a-z0-9]+", " ");
        return alnum.Trim();
    }

    private static void AddExclusionKeys(HashSet<string> excludedSet, string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return;
        }

        var fullKey = NormalizeTitleKey(rawTitle);
        if (!string.IsNullOrEmpty(fullKey))
        {
            excludedSet.Add(fullKey);
        }

        var stripped = StripFranchiseSuffix(rawTitle);
        var baseKey = NormalizeTitleKey(stripped);
        if (!string.IsNullOrEmpty(baseKey) && baseKey.Length >= 4)
        {
            excludedSet.Add(baseKey);
        }
    }

    private static string StripFranchiseSuffix(string title)
    {
        var cleaned = System.Text.RegularExpressions.Regex.Replace(title, @"\s*\(\d{4}\)\s*$", string.Empty).Trim();
        var colonIdx = cleaned.IndexOf(':');
        if (colonIdx > 2)
        {
            cleaned = cleaned[..colonIdx].Trim();
        }

        return System.Text.RegularExpressions.Regex.Replace(
            cleaned,
            @"\s+(Kai|One Pace|Season\s*\d+|Part\s*\d+|Movie\s*\d*)$",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
    }

    internal static bool IsTitleExcluded(string title, HashSet<string> excludedNormalized)
    {
        var key = NormalizeTitleKey(title);
        if (string.IsNullOrEmpty(key) || excludedNormalized.Contains(key))
        {
            return true;
        }

        var baseKey = NormalizeTitleKey(StripFranchiseSuffix(title));
        return !string.IsNullOrEmpty(baseKey) && excludedNormalized.Contains(baseKey);
    }

    private async Task EnrichItemAsync(RecommendationItem item, string mediaScope, PluginConfiguration config, CancellationToken cancellationToken)
    {
        try
        {
            var isAnimeScope = mediaScope is "anime_series" or "anime_movies" or "anime_mix" ||
                               item.Genres.Any(g => g.Contains("anime", StringComparison.OrdinalIgnoreCase));
            var expectedMediaType = string.Equals(item.MediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "tv";
            var matches = isAnimeScope
                ? await _seerrBridge.DiscoverAnimeAsync(item.Title, config, cancellationToken).ConfigureAwait(false)
                : await _seerrBridge.SearchMediaAsync(item.Title, expectedMediaType, config, cancellationToken).ConfigureAwait(false);
            if (matches.Count == 0 && !isAnimeScope)
            {
                matches = await _seerrBridge.DiscoverAnimeAsync(item.Title, config, cancellationToken).ConfigureAwait(false);
            }
            var best = matches.FirstOrDefault(m => string.Equals(m.Title, item.Title, StringComparison.OrdinalIgnoreCase))
                ?? matches.FirstOrDefault();

            if (best == null)
            {
                return;
            }

            item.PosterUrl = best.PosterUrl;
            item.Rating = best.Rating;
            item.VoteCount = best.VoteCount;
            item.OriginalLanguage = best.OriginalLanguage;
            if (best.GenreIds != null && best.GenreIds.Count > 0)
            {
                foreach (var g in MapTmdbGenreIds(best.GenreIds))
                {
                    if (!item.Genres.Contains(g, StringComparer.OrdinalIgnoreCase))
                    {
                        item.Genres.Add(g);
                    }
                }
            }

            item.IsAnime = (best.GenreIds != null && best.GenreIds.Contains(16)) ||
                           string.Equals(best.Source, "jikan", StringComparison.OrdinalIgnoreCase) ||
                           item.Genres.Any(g => g.Contains("anime", StringComparison.OrdinalIgnoreCase));
            item.MetadataSource = best.Source;
            if (!item.Year.HasValue && best.Year.HasValue)
            {
                item.Year = best.Year;
            }

            if (string.Equals(best.Source, "seerr", StringComparison.OrdinalIgnoreCase) && int.TryParse(best.Id, out var tmdbId))
            {
                item.TmdbId = tmdbId;
            }

            if (!string.IsNullOrWhiteSpace(best.Slug))
            {
                item.Slug = best.Slug;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Metadata enrichment failed for recommendation {Title}", item.Title);
        }
    }
}
