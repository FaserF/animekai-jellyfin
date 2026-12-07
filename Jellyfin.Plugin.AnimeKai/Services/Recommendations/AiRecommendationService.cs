using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Jellyfin.Plugin.AnimeKai.Models;
using Jellyfin.Plugin.AnimeKai.Providers.Consumet;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services.Recommendations;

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
    private readonly AnimeRequestService _requestService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AiRecommendationService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AiRecommendationService"/> class.
    /// </summary>
    public AiRecommendationService(
        UserTasteProfileService tasteService,
        RecommendationDismissalStore dismissalStore,
        OmniRouteChatClient chatClient,
        SeerrBridgeService seerrBridge,
        AnimeRequestService requestService,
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
    }

    /// <summary>
    /// Generates enriched, personalized recommendations (AI + optional Trending context, with Trending fallback when AI is disabled/unavailable).
    /// </summary>
    public async Task<RecommendationResponse> GenerateAsync(
        RecommendationRequest request,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        var count = Math.Clamp(request.Count > 0 ? request.Count : config.RecommendationDefaultCount, 1, 20);
        var minEpisodes = request.MinEpisodes > 0 ? request.MinEpisodes : config.RecommendationDefaultMinEpisodes;
        var audioPref = string.IsNullOrWhiteSpace(request.AudioPreference) ? config.RecommendationDefaultLanguage : request.AudioPreference;
        var mediaType = string.IsNullOrWhiteSpace(request.MediaType)
            ? (string.IsNullOrWhiteSpace(config.RecommendationDefaultMediaType) ? "mix_all" : config.RecommendationDefaultMediaType)
            : request.MediaType.Trim().ToLowerInvariant();

        var profile = _tasteService.BuildProfile(request.UserId, request.LibraryIds, config);
        var dismissed = _dismissalStore.GetDismissed(request.UserId);

        var excludedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

        var trendingCandidates = config.RecommendationIncludeTrendingContext || config.RecommendationIncludeTmdbSimilar || !config.EnableAiRecommendations
            ? await FetchDiscoveryCandidatesAsync(profile, mediaType, config, cancellationToken).ConfigureAwait(false)
            : new List<AnimeDiscoverItem>();

        List<RecommendationItem> items;
        string modelUsed;

        if (config.EnableAiRecommendations)
        {
            try
            {
                var (systemPrompt, userPrompt) = BuildPrompts(
                    profile,
                    dismissed,
                    trendingCandidates.Select(t => t.Title).ToList(),
                    Math.Min(count + 5, 25),
                    mediaType,
                    minEpisodes,
                    audioPref,
                    request.MoodPrompt,
                    request.MinYear ?? config.RecommendationMinYear);

                var rawContent = await _chatClient.CompleteAsync(config, systemPrompt, userPrompt, cancellationToken).ConfigureAwait(false);
                var parsedItems = ParseRecommendations(rawContent)
                    .Where(item => !string.IsNullOrWhiteSpace(item.Title) && !IsExcluded(item.Title, excludedSet))
                    .Take(count * 2)
                    .ToList();
                modelUsed = string.IsNullOrWhiteSpace(config.OmniRouteModel) ? "chat-cascade" : config.OmniRouteModel;

                var enrichTasks = parsedItems.Select(item => EnrichItemAsync(item, config, cancellationToken)).ToList();
                await Task.WhenAll(enrichTasks).ConfigureAwait(false);

                items = parsedItems
                    .Where(item => PassesFilters(item, request, config))
                    .Take(count)
                    .ToList();

                // Top up with TMDb/Seerr Similar & Discover if AI returned fewer passing items
                if (items.Count < count && trendingCandidates.Count > 0)
                {
                    var existing = new HashSet<string>(items.Select(i => i.Title), StringComparer.OrdinalIgnoreCase);
                    var fallback = BuildDiscoveryFallback(trendingCandidates, excludedSet, existing, request, config, count - items.Count);
                    items.AddRange(fallback);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "OmniRoute AI recommendation failed; falling back to TMDb/Seerr discovery.");
                if (trendingCandidates.Count == 0)
                {
                    trendingCandidates = await FetchDiscoveryCandidatesAsync(profile, mediaType, config, cancellationToken).ConfigureAwait(false);
                }

                items = BuildDiscoveryFallback(trendingCandidates, excludedSet, null, request, config, count);
                modelUsed = "tmdb-seerr-fallback";
            }
        }
        else
        {
            items = BuildDiscoveryFallback(trendingCandidates, excludedSet, null, request, config, count);
            modelUsed = "tmdb-seerr-only (AI disabled)";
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
        int minYear = 0)
    {
        var systemPrompt =
            "You are an expert film, TV series, and anime curator. Analyze the user's Jellyfin watch history and return ONLY a valid JSON array of objects (no markdown prose outside JSON). " +
            "Each object must have: title (string), year (int), mediaType (\"series\" or \"movie\"), episodeCount (int or null for movies), audioInfo (string), reason (string, concise 1-2 sentences referencing their taste), genres (string array). " +
            "NEVER recommend any title from the owned or dismissed exclusion lists (including spin-offs, fan-edits like 'Kai', or alternate titles of owned franchises). Prioritize strong storytelling from episode 1 and high production value.";

        var sb = new StringBuilder();
        sb.AppendLine($"Return exactly {count} recommendations for user '{profile.Username}'.");
        sb.AppendLine($"Media type filter: {mediaType}.");
        if (string.Equals(mediaType, "mix_all", StringComparison.OrdinalIgnoreCase))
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
        if (minYear > 0 && item.Year.HasValue && item.Year.Value < minYear)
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

    private async Task<List<AnimeDiscoverItem>> FetchDiscoveryCandidatesAsync(
        UserTasteProfile profile,
        string mediaScope,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var results = new List<AnimeDiscoverItem>();
        var includeMovies = mediaScope is "mix_all" or "movies" or "anime_movies" or "anime_mix";
        var includeSeries = mediaScope is "mix_all" or "series" or "anime_series" or "anime_mix" or "mix";
        var includeAnime = mediaScope is "mix_all" or "anime_series" or "anime_movies" or "anime_mix" or "mix";

        if (config.RecommendationIncludeTmdbSimilar && profile.SeedTmdbItems.Count > 0)
        {
            var animeOnly = mediaScope is "anime_series" or "anime_movies" or "anime_mix";
            var seeds = profile.SeedTmdbItems.Where(s =>
                (string.Equals(s.MediaType, "movie", StringComparison.OrdinalIgnoreCase) && includeMovies) ||
                (!string.Equals(s.MediaType, "movie", StringComparison.OrdinalIgnoreCase) && includeSeries));

            foreach (var seed in seeds.Take(4))
            {
                try
                {
                    var similar = await _seerrBridge.GetSimilarAsync(seed.TmdbId, seed.MediaType, config, cancellationToken).ConfigureAwait(false);
                    results.AddRange(similar.Where(s =>
                        !s.AlreadyInSeerr &&
                        (!animeOnly || string.Equals(s.OriginalLanguage, "ja", StringComparison.OrdinalIgnoreCase))));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Seerr similar fetch failed for {Title}", seed.Title);
                }
            }
        }

        if (includeMovies && mediaScope is not "anime_movies")
        {
            results.AddRange((await _seerrBridge.DiscoverMediaAsync("movie", config, cancellationToken).ConfigureAwait(false)).Where(m => !m.AlreadyInSeerr));
        }

        if (includeSeries && mediaScope is not "anime_series")
        {
            results.AddRange((await _seerrBridge.DiscoverMediaAsync("tv", config, cancellationToken).ConfigureAwait(false)).Where(t => !t.AlreadyInSeerr));
        }

        if (includeAnime)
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

                            var malId = el.TryGetProperty("mal_id", out var idEl) ? idEl.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture) : title;
                            double? score = el.TryGetProperty("score", out var sc) && sc.ValueKind == JsonValueKind.Number ? sc.GetDouble() : null;
                            int? year = el.TryGetProperty("year", out var yr) && yr.ValueKind == JsonValueKind.Number ? yr.GetInt32() : null;
                            string? synopsis = el.TryGetProperty("synopsis", out var syn) && syn.ValueKind == JsonValueKind.String ? syn.GetString() : null;
                            results.Add(new AnimeDiscoverItem(malId, title, synopsis, null, score, year, "jikan", SeerrBridgeService.ToSlug(title), MediaType: "tv", OriginalLanguage: "ja"));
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
                    results.AddRange(discovered.Where(d => !d.AlreadyInSeerr && string.Equals(d.OriginalLanguage, "ja", StringComparison.OrdinalIgnoreCase)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Seerr/Jikan trending discovery failed.");
                }
            }
        }

        if (includeAnime && !string.IsNullOrWhiteSpace(config.ConsumetApiUrl) && !config.ConsumetApiUrl.Contains("api.consumet.org", StringComparison.OrdinalIgnoreCase))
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
                    var readable = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(slug.Replace('-', ' '));
                    if (!results.Any(r => string.Equals(r.Title, readable, StringComparison.OrdinalIgnoreCase)))
                    {
                        results.Add(new AnimeDiscoverItem(slug, readable, null, null, null, null, "consumet", slug));
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Consumet trending slug fetch failed.");
            }
        }

        return results.DistinctBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<RecommendationItem> BuildDiscoveryFallback(
        IReadOnlyList<AnimeDiscoverItem> candidates,
        HashSet<string> excludedSet,
        HashSet<string>? alreadySelected,
        RecommendationRequest request,
        PluginConfiguration config,
        int count)
    {
        var result = new List<RecommendationItem>();
        foreach (var c in candidates.OrderByDescending(x => x.Rating ?? 0).ThenByDescending(x => x.VoteCount ?? 0))
        {
            if (result.Count >= count)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(c.Title) || IsExcluded(c.Title, excludedSet) || (alreadySelected != null && alreadySelected.Contains(c.Title.Trim())))
            {
                continue;
            }

            var itemType = string.Equals(c.MediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "series";
            var scope = (request.MediaType ?? "mix").Trim().ToLowerInvariant();
            if ((scope is "anime_series" or "series") && itemType == "movie")
            {
                continue;
            }
            if ((scope is "anime_movies" or "movies") && itemType == "series")
            {
                continue;
            }

            var isAnime = (c.GenreIds != null && c.GenreIds.Contains(16)) || string.Equals(c.Source, "jikan", StringComparison.OrdinalIgnoreCase) || string.Equals(c.Source, "consumet", StringComparison.OrdinalIgnoreCase);
            var mappedGenres = MapTmdbGenreIds(c.GenreIds);
            var item = new RecommendationItem
            {
                Title = c.Title,
                Year = c.Year,
                MediaType = itemType,
                AudioInfo = isAnime ? "Anime / Stream" : "TMDb / Seerr",
                Reason = string.IsNullOrWhiteSpace(c.Overview)
                    ? $"Recommended from {c.Source} based on your watch history."
                    : (c.Overview.Length > 180 ? c.Overview[..180] + "..." : c.Overview),
                PosterUrl = c.PosterUrl,
                Rating = c.Rating,
                VoteCount = c.VoteCount,
                OriginalLanguage = c.OriginalLanguage,
                Genres = mappedGenres,
                IsAnime = isAnime,
                MetadataSource = c.Source,
                TmdbId = string.Equals(c.Source, "seerr", StringComparison.OrdinalIgnoreCase) && int.TryParse(c.Id, out var id) ? id : null,
                Slug = string.IsNullOrWhiteSpace(c.Slug) ? SeerrBridgeService.ToSlug(c.Title) : c.Slug
            };

            if (PassesFilters(item, request, config))
            {
                result.Add(item);
            }
        }

        return result;
    }

    /// <summary>
    /// Normalizes a title for fuzzy owned/dismissed matching (strips trailing year and punctuation).
    /// </summary>
    private static List<string> MapTmdbGenreIds(IReadOnlyList<int>? genreIds)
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

    private static bool IsExcluded(string title, HashSet<string> excludedNormalized)
    {
        var key = NormalizeTitleKey(title);
        if (string.IsNullOrEmpty(key) || excludedNormalized.Contains(key))
        {
            return true;
        }

        var baseKey = NormalizeTitleKey(StripFranchiseSuffix(title));
        return !string.IsNullOrEmpty(baseKey) && excludedNormalized.Contains(baseKey);
    }

    private async Task EnrichItemAsync(RecommendationItem item, PluginConfiguration config, CancellationToken cancellationToken)
    {
        try
        {
            var matches = await _seerrBridge.DiscoverAnimeAsync(item.Title, config, cancellationToken).ConfigureAwait(false);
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
