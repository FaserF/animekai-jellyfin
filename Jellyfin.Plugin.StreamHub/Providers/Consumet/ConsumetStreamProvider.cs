using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Consumet;

/// <summary>
/// Provider for Consumet / AniCli HLS Scraper Gateway.
/// Bridges an external self-hosted Consumet container (e.g. gogoanime, zoro, animepahe) to stream any anime series via direct HLS (.m3u8).
/// </summary>
public class ConsumetStreamProvider : IAnimeStreamProvider
{
    internal static readonly AsyncLocal<string?> RequestedSlugContext = new();
    private readonly HttpClient _httpClient;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ConsumetStreamProvider> _logger;
    private readonly YouTubeFanDubService? _youTubeFanDubService;
    private readonly ILibraryMonitor? _libraryMonitor;
    private readonly Services.Recommendations.RecommendationDismissalStore? _dismissalStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsumetStreamProvider"/> class.
    /// </summary>
    public ConsumetStreamProvider(
        HttpClient httpClient,
        ILibraryManager libraryManager,
        ILogger<ConsumetStreamProvider> logger,
        YouTubeFanDubService? youTubeFanDubService = null,
        ILibraryMonitor? libraryMonitor = null,
        Services.Recommendations.RecommendationDismissalStore? dismissalStore = null)
    {
        _httpClient = httpClient;
        _libraryManager = libraryManager;
        _logger = logger;
        _youTubeFanDubService = youTubeFanDubService;
        _libraryMonitor = libraryMonitor;
        _dismissalStore = dismissalStore;
    }

    /// <inheritdoc />
    public string ProviderId => "consumet";

    /// <inheritdoc />
    public string DisplayName => "Consumet HLS Gateway";

    /// <inheritdoc />
    public bool IsEnabled(PluginConfiguration config) => config.EnableConsumet;

    /// <inheritdoc />
    public async Task<ProviderSyncResult> SyncEpisodesAsync(SyncContext context, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var config = context.Configuration;
        var subscribedShows = (config.ConsumetSubscribedShows ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var subscribedSet = new HashSet<string>(subscribedShows, StringComparer.OrdinalIgnoreCase);

        var baseUrl = EnsureTrailingSlash(config.ConsumetApiUrl);
        if (string.IsNullOrWhiteSpace(config.ConsumetApiUrl) || baseUrl.Contains("api.consumet.org", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Consumet HLS Gateway requires a self-hosted or custom private API server; public api.consumet.org is decommissioned. Skipping sync.");
            return new ProviderSyncResult(ProviderId, DisplayName, true, 0, "Consumet skipped: requires a configured private or self-hosted API instance.");
        }

        var provider = string.IsNullOrWhiteSpace(config.ConsumetProvider) ? "gogoanime" : config.ConsumetProvider.ToLowerInvariant();
        var singleSlug = RequestedSlugContext.Value;
        var requestedSlugs = string.IsNullOrWhiteSpace(singleSlug)
            ? Array.Empty<string>()
            : singleSlug.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var isTargetedRequest = requestedSlugs.Length > 0;
        var trendingSlugs = (!isTargetedRequest && config.EnableConsumetTrending)
            ? await ConsumetTrendingHelper.FetchTrendingSlugsAsync(_httpClient, baseUrl, provider, config.ConsumetTrendingFeed, config.ConsumetTrendingLimit, _logger, cancellationToken).ConfigureAwait(false)
            : new List<string>();
        var trendingSet = new HashSet<string>(trendingSlugs, StringComparer.OrdinalIgnoreCase);
        var shows = isTargetedRequest
            ? requestedSlugs.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : subscribedShows.Concat(trendingSlugs).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (shows.Length == 0)
        {
            return new ProviderSyncResult(ProviderId, DisplayName, true, 0, "Consumet enabled, but no subscribed or trending shows configured.");
        }

        var targetBaseDir = ResolveTargetDirectory(config, context.StorageRoot);
        Directory.CreateDirectory(targetBaseDir);
        var resolvedTvRootGlobal = string.Equals(targetBaseDir, context.StorageRoot, StringComparison.OrdinalIgnoreCase)
            ? AnimeStorageLinker.ResolveTvStorageRoot(targetBaseDir)
            : targetBaseDir;
        var tvDirIndex = BuildTvDirectoryIndex("/data/tv", resolvedTvRootGlobal);

        var totalSynced = 0;
        var isLocalProxy = baseUrl.Contains("consumet-proxy", StringComparison.OrdinalIgnoreCase) ||
                           baseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                           baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase);
        using var gate = new SemaphoreSlim(isLocalProxy ? 6 : 2, isLocalProxy ? 6 : 2);
        var completed = 0;

        var tasks = shows.Select(async (showSlug, i) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (config.EnableOnePace && System.Text.RegularExpressions.Regex.IsMatch(showSlug, @"^one-piece-\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    return;
                }

                // Universal trending filter: skip obscure unsubscribed entries with random hex-ID suffixes (e.g. "*-b0061", "*-b0061-1234", "*-75efc")
                if (!subscribedSet.Contains(showSlug) &&
                    System.Text.RegularExpressions.Regex.IsMatch(showSlug, @"-[0-9a-f]{5}(?:-\d+)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    return;
                }

                // Permanent blocklist filter (always enforced, even if previously subscribed)
                var excludedTokens = (config.ConsumetExcludedShows ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (excludedTokens.Any(tok => showSlug.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogInformation("Skipping excluded show slug {Slug} (matched ConsumetExcludedShows).", showSlug);
                    return;
                }

                // Companion "picture drama"/"recap" entries are side material of an existing series and must never
                // be synced as its own multi-episode show or dumped into Season 00 (e.g. Arifureta picture drama).
                if (!subscribedSet.Contains(showSlug) &&
                    (showSlug.Contains("picture-drama", StringComparison.OrdinalIgnoreCase) ||
                     showSlug.Contains("recap", StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogInformation("Skipping companion special slug {Slug} (picture drama/recap companion).", showSlug);
                    return;
                }

                var infoUrl = $"{baseUrl}anime/{provider}/info/{Uri.EscapeDataString(showSlug)}";
                if (!isLocalProxy && i > 0)
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }

                HttpResponseMessage? response = await SendWithRetryAsync(infoUrl, maxAttempts: 4, cancellationToken).ConfigureAwait(false);

                using (response)
                {
                    if (response == null || !response.IsSuccessStatusCode)
                    {
                        _logger.LogInformation("Consumet info returned {Status} for {Slug} at {Url}", response?.StatusCode, showSlug, infoUrl);
                        return;
                    }

                    var contentType = response.Content.Headers.ContentType?.MediaType;
                    if (contentType != null && !contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation("Consumet API at {Url} returned non-JSON content type ({ContentType}). Skipping.", infoUrl, contentType);
                        return;
                    }

                    var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var info = JsonSerializer.Deserialize<ConsumetAnimeInfo>(json);
                    if (info == null || info.Episodes == null || info.Episodes.Count == 0)
                    {
                        return;
                    }

                    if (!subscribedSet.Contains(showSlug) &&
                        config.ConsumetMaxTrendingEpisodes > 0 &&
                        info.Episodes.Count > config.ConsumetMaxTrendingEpisodes)
                    {
                        _logger.LogInformation(
                            "Skipping oversized trending series {Slug} ({Count} episodes > limit {Limit})",
                            showSlug,
                            info.Episodes.Count,
                            config.ConsumetMaxTrendingEpisodes);
                        return;
                    }

                    if (config.ConsumetMaxEpisodesPerSeries > 0 && info.Episodes.Count > config.ConsumetMaxEpisodesPerSeries)
                    {
                        info.Episodes = info.Episodes
                            .OrderBy(e => e.Number)
                            .Skip(info.Episodes.Count - config.ConsumetMaxEpisodesPerSeries)
                            .ToList();
                    }

                    var rawShowTitle = StripCrypticHexSuffix(info.GetPrimaryTitle());
                    if (excludedTokens.Any(tok => rawShowTitle.Contains(tok, StringComparison.OrdinalIgnoreCase)) ||
                        (!subscribedSet.Contains(showSlug) && IsDismissedByAnyUser(rawShowTitle)))
                    {
                        _logger.LogInformation("Skipping excluded/dismissed show {Title} ({Slug}).", rawShowTitle, showSlug);
                        return;
                    }

                    var specialSynced = await AnimeStorageMigration.TrySyncSpecialsToExistingSeriesAsync(
                        _libraryManager,
                        info,
                        rawShowTitle,
                        showSlug,
                        null,
                        (strmPath, epId) => ResolveOrReadEpisodeUrlAsync(strmPath, epId, baseUrl, provider, config.PublicServerUrl, cancellationToken),
                        _logger,
                        cancellationToken,
                        _httpClient).ConfigureAwait(false);
                    if (specialSynced >= 0)
                    {
                        Interlocked.Add(ref totalSynced, specialSynced);
                        return;
                    }

                    var tvRoots = new[] { AnimeStorageLinker.ResolveTvStorageRoot(targetBaseDir), targetBaseDir, "/data/tv" };
                    var (showTitle, seasonNumber, episodeOffset, isDynamicSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(rawShowTitle, showSlug, null, tvRoots);
                    if (!isDynamicSpecial && info.Episodes.Count <= 4)
                    {
                        var prefixParent = tvDirIndex.Exact.Values
                            .Select(Path.GetFileName)
                            .Where(p => !string.IsNullOrWhiteSpace(p) &&
                                        showTitle.Length > p!.Length + 1 &&
                                        showTitle.StartsWith(p + " ", StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(p => p!.Length)
                            .FirstOrDefault();
                        if (!string.IsNullOrWhiteSpace(prefixParent))
                        {
                            showTitle = prefixParent!;
                            seasonNumber = 0;
                            isDynamicSpecial = true;
                        }
                    }
                    var safeTitle = Sanitize(showTitle);
                    var resolvedTvRoot = string.Equals(targetBaseDir, context.StorageRoot, StringComparison.OrdinalIgnoreCase)
                        ? AnimeStorageLinker.ResolveTvStorageRoot(targetBaseDir)
                        : targetBaseDir;
                    string ResolveShowDir(string tvRoot, string title)
                    {
                        var exactTv = Path.Combine("/data/tv", title);
                        if (Directory.Exists(exactTv)) return exactTv;
                        var norm = new string(CleanDirKey(title).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                        if (tvDirIndex.Exact.TryGetValue(norm, out var cachedExact) &&
                            cachedExact.StartsWith("/data/tv", StringComparison.OrdinalIgnoreCase))
                        {
                            return cachedExact;
                        }

                        var normTokens = StripStopWords(CleanDirKey(title));
                        if (normTokens.Length >= 20 &&
                            tvDirIndex.Tokens.TryGetValue(normTokens, out var cachedTok) &&
                            cachedTok.StartsWith("/data/tv", StringComparison.OrdinalIgnoreCase))
                        {
                            return cachedTok;
                        }

                        var exactRoot = Path.Combine(tvRoot, title);
                        if (Directory.Exists(exactRoot)) return exactRoot;
                        if (cachedExact != null) return cachedExact;
                        if (normTokens.Length >= 20 && tvDirIndex.Tokens.TryGetValue(normTokens, out var fallbackTok)) return fallbackTok;
                        return exactRoot;
                    }
                    var probeTvDir = ResolveShowDir(resolvedTvRoot, safeTitle);
                    static string ResolveMovieDir(string moviesRoot, string title)
                    {
                        var exact = Path.Combine(moviesRoot, title);
                        if (Directory.Exists(exact) || !Directory.Exists(moviesRoot)) return exact;
                        var norm = new string(title.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                        foreach (var dir in Directory.EnumerateDirectories(moviesRoot))
                        {
                            var name = Path.GetFileName(dir);
                            var nameNoYear = System.Text.RegularExpressions.Regex.Replace(name, @"\s*\(\d{4}\)\s*$", string.Empty);
                            var dirNorm = new string(nameNoYear.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                            if (dirNorm == norm) return dir;
                        }
                        return exact;
                    }
                    var moviesRoot = AnimeStorageLinker.ResolveMoviesStorageRoot(context.StorageRoot);
                    var probeMovieDir = ResolveMovieDir(moviesRoot, safeTitle);

                    static bool IsMainNfoIncomplete(string nfo)
                    {
                        if (!File.Exists(nfo))
                        {
                            return true;
                        }

                        var txt = File.ReadAllText(nfo);
                        var isTvShow = Path.GetFileName(nfo).Equals("tvshow.nfo", StringComparison.OrdinalIgnoreCase);
                        return string.IsNullOrWhiteSpace(txt) ||
                               txt.Contains("Streamed via ", StringComparison.OrdinalIgnoreCase) ||
                               txt.Contains("<plot />", StringComparison.OrdinalIgnoreCase) ||
                               txt.Contains("<plot></plot>", StringComparison.OrdinalIgnoreCase) ||
                               txt.Contains("<lockdata>false</lockdata>", StringComparison.OrdinalIgnoreCase) ||
                               (isTvShow && !txt.Contains("<year>", StringComparison.OrdinalIgnoreCase)) ||
                               (!txt.Contains("<imdbid>", StringComparison.OrdinalIgnoreCase) &&
                                !txt.Contains("<imdb_id>", StringComparison.OrdinalIgnoreCase) &&
                                !txt.Contains("<tmdbid>", StringComparison.OrdinalIgnoreCase) &&
                                !txt.Contains("type=\"imdb\"", StringComparison.OrdinalIgnoreCase) &&
                                !txt.Contains("type=\"tmdb\"", StringComparison.OrdinalIgnoreCase));
                    }

                    static bool HasIncompleteEpisodeNfos(string tvDir, int sNum)
                    {
                        var sDir = Path.Combine(tvDir, $"Season {sNum:D2}");
                        if (!Directory.Exists(sDir))
                        {
                            return true;
                        }

                        var strms = Directory.GetFiles(sDir, "*.strm");
                        if (strms.Length == 0)
                        {
                            return true;
                        }

                        foreach (var strm in strms)
                        {
                            var epNfo = Path.ChangeExtension(strm, ".nfo");
                            if (!File.Exists(epNfo))
                            {
                                return true;
                            }

                            var txt = File.ReadAllText(epNfo);
                            if (string.IsNullOrWhiteSpace(txt) ||
                                txt.Contains("<lockdata>false</lockdata>", StringComparison.OrdinalIgnoreCase) ||
                                txt.Contains("<plot />", StringComparison.OrdinalIgnoreCase) ||
                                txt.Contains("<plot></plot>", StringComparison.OrdinalIgnoreCase) ||
                                !txt.Contains("<title>", StringComparison.OrdinalIgnoreCase) ||
                                System.Text.RegularExpressions.Regex.IsMatch(txt, @"<title>\s*(?:Episode|Folge)\s+\d+\s*</title>", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                                (sNum >= 1 && txt.Contains("<episode>0</episode>", StringComparison.OrdinalIgnoreCase)))
                            {
                                return true;
                            }
                        }

                        return false;
                    }

                    static bool CheckNeedsEnrich(string tvDir, string movieDir, int sNum, bool expectMovieHint)
                    {
                        var tvNfo = Path.Combine(tvDir, "tvshow.nfo");
                        var mvNfo = Path.Combine(movieDir, "movie.nfo");
                        var mainNfo = expectMovieHint && File.Exists(mvNfo) ? mvNfo : (File.Exists(mvNfo) ? mvNfo : tvNfo);
                        if (IsMainNfoIncomplete(mainNfo))
                        {
                            return true;
                        }

                        return !expectMovieHint && HasIncompleteEpisodeNfos(tvDir, sNum);
                    }

                    var canBeMovie = info.Episodes.Count <= 2;
                    var expectMovieHint = canBeMovie && (
                        string.Equals(info.Type, "MOVIE", StringComparison.OrdinalIgnoreCase) ||
                        AnimeStorageMigration.IsMovieHint($"{rawShowTitle} {showSlug}") ||
                        (info.Episodes.Count == 1 && rawShowTitle.Contains("Infinity Castle", StringComparison.OrdinalIgnoreCase)));
                    var nfoHints = ConsumetEpisodeFallbackEnricher.ReadExistingNfoHints(
                        Path.Combine(probeMovieDir, "movie.nfo"),
                        Path.Combine(probeTvDir, "tvshow.nfo"));
                    var needsEnrich = CheckNeedsEnrich(probeTvDir, probeMovieDir, seasonNumber, expectMovieHint);
                    var minYear = config.ConsumetMinYear > 0 ? config.ConsumetMinYear : config.RecommendationMinYear;
                    var requiresYearCheck = !subscribedSet.Contains(showSlug) && minYear > 0;
                    EnrichedSeriesMeta? enriched = (needsEnrich || requiresYearCheck)
                        ? await ConsumetMetadataEnricher.FetchAsync(
                            _httpClient,
                            rawShowTitle,
                            _logger,
                            cancellationToken,
                            expectMovie: expectMovieHint,
                            targetSeason: seasonNumber,
                            nfoHints: nfoHints).ConfigureAwait(false)
                        : null;

                    if (requiresYearCheck && (enriched?.Year == null || enriched.Year.Value < minYear))
                    {
                        _logger.LogInformation(
                            "Skipping trending show {Title} ({Slug}) due to MinYear {MinYear} (resolved year: {Year}).",
                            rawShowTitle,
                            showSlug,
                            minYear,
                            enriched?.Year?.ToString() ?? "unknown");
                        return;
                    }

                    if (enriched != null)
                    {
                        var (dynTitle, dynSeason, dynOffset, dynSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(rawShowTitle, showSlug, enriched, tvRoots);
                        var isMovieEnriched = canBeMovie && (
                            string.Equals(info.Type, "MOVIE", StringComparison.OrdinalIgnoreCase) ||
                            enriched.IsMovie ||
                            AnimeStorageMigration.IsMovieHint($"{rawShowTitle} {showSlug}"));
                        if (isMovieEnriched)
                        {
                            dynSpecial = false;
                            dynSeason = 1;
                            dynTitle = rawShowTitle;
                        }
                        else if (dynSpecial && info.Episodes.Count > 6 &&
                            enriched.RuntimeMinutes is not (> 0 and <= 12) &&
                            !rawShowTitle.Contains("OVA", StringComparison.OrdinalIgnoreCase) &&
                            !rawShowTitle.Contains("Special", StringComparison.OrdinalIgnoreCase) &&
                            !rawShowTitle.Contains("Mysticism Class", StringComparison.OrdinalIgnoreCase))
                        {
                            dynSpecial = false;
                            dynSeason = enriched.SequelNumber is >= 2 ? enriched.SequelNumber.Value : 2;
                        }

                        showTitle = StripCrypticHexSuffix(dynTitle);
                        seasonNumber = dynSeason;
                        episodeOffset = dynOffset;
                        isDynamicSpecial = dynSpecial;
                        safeTitle = Sanitize(showTitle);
                        probeTvDir = ResolveShowDir(resolvedTvRoot, safeTitle);
                        probeMovieDir = ResolveMovieDir(moviesRoot, safeTitle);
                        needsEnrich = CheckNeedsEnrich(probeTvDir, probeMovieDir, seasonNumber, isMovieEnriched);
                    }

                    var isMovie = canBeMovie && !isDynamicSpecial && (
                        string.Equals(info.Type, "MOVIE", StringComparison.OrdinalIgnoreCase) ||
                        enriched?.IsMovie == true ||
                        Directory.Exists(probeMovieDir) ||
                        File.Exists(Path.Combine(probeMovieDir, "movie.nfo")) ||
                        AnimeStorageMigration.IsMovieHint($"{showTitle} {showSlug}"));
                    if (isMovie)
                    {
                        showTitle = rawShowTitle;
                        safeTitle = Sanitize(showTitle);
                        probeMovieDir = ResolveMovieDir(moviesRoot, safeTitle);
                    }

                    var displayShowTitle = seasonNumber > 1 ? showTitle : (enriched?.Title ?? showTitle);
                    var showPlot = !string.IsNullOrWhiteSpace(enriched?.Plot) ? enriched.Plot : (info.Description ?? string.Empty);
                    var showGenres = enriched?.Genres.Count > 0 ? enriched.Genres : info.Genres;
                    var showPoster = enriched?.PosterUrl ?? info.Image ?? info.Cover;
                    var showBanner = enriched?.BannerUrl;

                    var targetShowDir = isMovie ? probeMovieDir : probeTvDir;
                    if (isMovie && Directory.Exists(probeTvDir))
                    {
                        try
                        {
                            var hasMultiSeason = Directory.EnumerateDirectories(probeTvDir, "Season *")
                                .Any(sd => !string.Equals(Path.GetFileName(sd), "Season 00", StringComparison.OrdinalIgnoreCase) &&
                                           !string.Equals(Path.GetFileName(sd), "Season 01", StringComparison.OrdinalIgnoreCase));
                            var s1Dir = Path.Combine(probeTvDir, "Season 01");
                            var s1Count = Directory.Exists(s1Dir) ? Directory.GetFiles(s1Dir, "*.strm").Length + Directory.GetFiles(s1Dir, "*.mkv").Length : 0;
                            if (!hasMultiSeason && s1Count <= 1)
                            {
                                Directory.Delete(probeTvDir, true);
                                _logger.LogInformation("Removed stale TV duplicate folder for movie {Dir}", probeTvDir);
                            }
                        }
                        catch (IOException)
                        {
                            // Ignore transient lock
                        }
                    }
                    else if (!isMovie && Directory.Exists(probeMovieDir) && info.Episodes.Count > 2)
                    {
                        try
                        {
                            Directory.Delete(probeMovieDir, true);
                            _logger.LogInformation("Removed stale movie duplicate folder for TV series {Dir}", probeMovieDir);
                        }
                        catch (IOException)
                        {
                            // Ignore transient lock
                        }
                    }
                    var existedBefore = Directory.Exists(targetShowDir);
                    try
                    {
                        Directory.CreateDirectory(targetShowDir);
                    }
                    catch (IOException ex) when (!isMovie && targetShowDir.StartsWith("/data/tv", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning(ex, "FUSE/cloud_pool write error for {Dir}; falling back to local {LocalRoot}", targetShowDir, resolvedTvRoot);
                        targetShowDir = Path.Combine(resolvedTvRoot, safeTitle);
                        existedBefore = Directory.Exists(targetShowDir);
                        Directory.CreateDirectory(targetShowDir);
                    }
                    ConsumetTrendingHelper.UpdateTrendingMarker(targetShowDir, showSlug, subscribedSet.Contains(showSlug), existedBefore);
                    var nfoPath = Path.Combine(targetShowDir, isMovie ? "movie.nfo" : "tvshow.nfo");
                    var existingMainNfoExists = File.Exists(nfoPath);
                    var canOverwriteMainNfo = !existingMainNfoExists ||
                        (needsEnrich && seasonNumber == 1 && episodeOffset == 0 && enriched != null &&
                         (!string.IsNullOrWhiteSpace(enriched.Plot) ||
                          !string.IsNullOrWhiteSpace(enriched.TvdbId) ||
                          !string.IsNullOrWhiteSpace(enriched.ImdbId) ||
                          !string.IsNullOrWhiteSpace(enriched.TmdbId)));
                    if (canOverwriteMainNfo)
                    {
                        var nfoShowTitle = System.Text.RegularExpressions.Regex.Replace(displayShowTitle, @"\s*\((?:19|20)\d{2}\)\s*$", string.Empty).Trim();
                        var nfoOriginalTitle = System.Text.RegularExpressions.Regex.Replace(enriched?.OriginalTitle ?? showTitle, @"\s*\((?:19|20)\d{2}\)\s*$", string.Empty).Trim();
                        var content = isMovie
                            ? AnimeStorageLinker.BuildMovieNfo(nfoShowTitle, showPlot, nfoOriginalTitle, showGenres, enriched?.Studio, showPoster, enriched?.ImdbId, enriched?.Rating, enriched?.TmdbId, enriched?.Year, enriched?.RuntimeMinutes)
                            : AnimeStorageLinker.BuildTvShowNfo(nfoShowTitle, showPlot, nfoOriginalTitle, showGenres, enriched?.Studio, showPoster, enriched?.TvdbId, enriched?.ImdbId, enriched?.Rating, enriched?.TmdbId, enriched?.Year);
                        await AnimeStorageLinker.WriteIfChangedAsync(nfoPath, content, cancellationToken).ConfigureAwait(false);
                    }

                    await ConsumetMetadataEnricher.DownloadArtworkIfMissingAsync(_httpClient, targetShowDir, showPoster, showBanner, _logger, cancellationToken).ConfigureAwait(false);

                    var ep0Watch = info.Episodes.Count > 0 && config.EnableMultiVersionFiles
                        ? await ConsumetMetadataEnricher.FetchWatchMetadataAsync(
                            _httpClient,
                            ConsumetMetadataEnricher.BuildConsumetStrmUrl(info.Episodes[0].Id, baseUrl, provider, config.PublicServerUrl),
                            baseUrl,
                            _logger,
                            cancellationToken).ConfigureAwait(false)
                        : null;
                    var hasDub = !string.IsNullOrWhiteSpace(ep0Watch?.DubUrl);

                    if (isMovie)
                    {
                        var ep = info.Episodes[0];
                        var strmFile = Path.Combine(targetShowDir, $"{safeTitle}.strm");
                        var streamUrl = await ResolveOrReadEpisodeUrlAsync(strmFile, ep.Id, baseUrl, provider, config.PublicServerUrl, cancellationToken).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(streamUrl))
                        {
                            await ConsumetMetadataEnricher.WriteMultiVersionStrmAsync(targetShowDir, safeTitle, streamUrl, hasDub, cancellationToken).ConfigureAwait(false);
                            ConsumetEpisodeFallbackEnricher.CleanupDuplicateMovieFiles(targetShowDir, safeTitle);
                            Interlocked.Increment(ref totalSynced);
                        }

                        return;
                    }

                    var seasonFolder = $"Season {seasonNumber:D2}";
                    var targetSeasonDir = Path.Combine(targetShowDir, seasonFolder);
                    Directory.CreateDirectory(targetSeasonDir);
                    var writeDir = targetSeasonDir;
                    var seasonRealVideos = ConsumetEpisodeFallbackEnricher.GetSeasonRealVideoEpisodes(writeDir);
                    var matchedRealShowDir = ResolveShowDir("/data/tv", safeTitle);
                    if (Directory.Exists(matchedRealShowDir) &&
                        !string.Equals(matchedRealShowDir, targetShowDir, StringComparison.OrdinalIgnoreCase))
                    {
                        var realSeasonDir = Path.Combine(matchedRealShowDir, seasonFolder);
                        foreach (var realEp in ConsumetEpisodeFallbackEnricher.GetSeasonRealVideoEpisodes(realSeasonDir))
                        {
                            seasonRealVideos.Add(realEp);
                        }
                    }

                    var seenEpisodes = new HashSet<int>();
                    var epIndex = 0;
                    foreach (var ep in info.Episodes)
                    {
                        epIndex++;
                        cancellationToken.ThrowIfCancellationRequested();
                        var rawEpNum = (ep.Number <= 0 && seasonNumber >= 1) ? epIndex : ep.Number;
                        if (!seenEpisodes.Add(rawEpNum))
                        {
                            continue;
                        }

                        var rawEpTitle = string.IsNullOrWhiteSpace(ep.Title) ? $"Episode {rawEpNum}" : ep.Title;
                        var effectiveEpNum = rawEpNum + episodeOffset;
                        EnrichedEpisodeMeta? epMeta = null;
                        if (enriched?.Episodes.TryGetValue(rawEpNum, out epMeta) != true && effectiveEpNum != rawEpNum)
                        {
                            enriched?.Episodes.TryGetValue(effectiveEpNum, out epMeta);
                        }

                        var epTitle = !string.IsNullOrWhiteSpace(epMeta?.Title) ? epMeta.Title : rawEpTitle;
                        var fileNameTitle = AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(rawEpTitle, displayShowTitle) && !string.IsNullOrWhiteSpace(epMeta?.Title)
                            ? epMeta.Title
                            : rawEpTitle;
                        var fileNameBase = $"{safeTitle} - S{seasonNumber:D2}E{effectiveEpNum:D2} - {Sanitize(fileNameTitle)}";

                        var strmFile = Path.Combine(writeDir, $"{fileNameBase}.strm");
                        var nfoFile = Path.Combine(writeDir, $"{fileNameBase}.nfo");

                        if (seasonRealVideos.Contains((seasonNumber, effectiveEpNum)))
                        {
                            ConsumetEpisodeFallbackEnricher.CleanupDuplicateEpisodeFiles(writeDir, seasonNumber, effectiveEpNum, "__none__", false);
                            continue;
                        }

                        var streamUrl = await ResolveOrReadEpisodeUrlAsync(strmFile, ep.Id, baseUrl, provider, config.PublicServerUrl, cancellationToken).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(streamUrl))
                        {
                            continue;
                        }

                        await ConsumetMetadataEnricher.WriteMultiVersionStrmAsync(writeDir, fileNameBase, streamUrl, hasDub, cancellationToken).ConfigureAwait(false);
                        ConsumetEpisodeFallbackEnricher.CleanupDuplicateEpisodeFiles(writeDir, seasonNumber, effectiveEpNum, fileNameBase, hasDub && config.EnableMultiVersionFiles);

                        var splitMulti = hasDub && config.EnableMultiVersionFiles;
                        var dubNfo = Path.Combine(writeDir, $"{fileNameBase} - [English (Dub)].nfo");
                        var subNfo = Path.Combine(writeDir, $"{fileNameBase} - [Japanese (Sub)].nfo");
                        var targetNfoForCheck = splitMulti ? subNfo : nfoFile;
                        var existingEpNfoIncomplete = !File.Exists(targetNfoForCheck) ||
                            File.ReadAllText(targetNfoForCheck) is var epTxt &&
                            (epTxt.Contains("<lockdata>false</lockdata>", StringComparison.OrdinalIgnoreCase) ||
                             epTxt.Contains("<plot />", StringComparison.OrdinalIgnoreCase) ||
                             epTxt.Contains("<plot></plot>", StringComparison.OrdinalIgnoreCase) ||
                             !epTxt.Contains("<title>", StringComparison.OrdinalIgnoreCase));
                        var hasBetterEpMeta = epMeta != null && (!string.IsNullOrWhiteSpace(epMeta.Title) || !string.IsNullOrWhiteSpace(epMeta.Overview));
                        var epTitleIsGeneric = AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(epTitle, displayShowTitle);
                        var epPlot = !string.IsNullOrWhiteSpace(epMeta?.Overview) ? epMeta.Overview : (ep.Description ?? showPlot);
                        var hasMeaningfulEpMeta = hasBetterEpMeta || !epTitleIsGeneric || !string.IsNullOrWhiteSpace(epPlot);
                        var needNfoWrite = hasMeaningfulEpMeta && (
                            !File.Exists(targetNfoForCheck) ||
                            (existingEpNfoIncomplete && (hasBetterEpMeta || enriched != null)) ||
                            (splitMulti && (!File.Exists(dubNfo) || !File.Exists(subNfo))));
                        if (needNfoWrite)
                        {
                            var epNfo = (enriched == null && File.Exists(nfoFile))
                                ? await File.ReadAllTextAsync(nfoFile, cancellationToken).ConfigureAwait(false)
                                : AnimeStorageLinker.BuildEpisodeNfo(
                                    epTitle,
                                    displayShowTitle,
                                    seasonNumber,
                                    effectiveEpNum,
                                    epPlot,
                                    !string.IsNullOrWhiteSpace(epMeta?.ImageUrl) ? epMeta.ImageUrl : (ep.Image ?? showPoster),
                                    rating: epMeta?.Rating ?? enriched?.Rating,
                                    aired: epMeta?.AirDate);

                            if (splitMulti)
                            {
                                await AnimeStorageLinker.WriteIfChangedAsync(dubNfo, epNfo, cancellationToken).ConfigureAwait(false);
                                await AnimeStorageLinker.WriteIfChangedAsync(subNfo, epNfo, cancellationToken).ConfigureAwait(false);
                                if (File.Exists(nfoFile)) File.Delete(nfoFile);
                            }
                            else
                            {
                                await AnimeStorageLinker.WriteIfChangedAsync(nfoFile, epNfo, cancellationToken).ConfigureAwait(false);
                                if (File.Exists(dubNfo)) File.Delete(dubNfo);
                                if (File.Exists(subNfo)) File.Delete(subNfo);
                            }
                        }

                        Interlocked.Increment(ref totalSynced);
                    }

                    PruneEmptySeasonAndShowDir(writeDir, targetShowDir, matchedRealShowDir);
                    _libraryMonitor?.ReportFileSystemChanged(targetShowDir);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation(ex, "Could not sync Consumet anime {Show} from {Url}", showSlug, baseUrl);
            }
            finally
            {
                gate.Release();
                var done = Interlocked.Increment(ref completed);
                progress?.Report((double)done / shows.Length * 100.0);
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (config.EnableConsumetTrending && trendingSet.Count > 0)
        {
            var roots = new[] { AnimeStorageLinker.ResolveTvStorageRoot(targetBaseDir), AnimeStorageLinker.ResolveMoviesStorageRoot(context.StorageRoot), targetBaseDir };
            ConsumetTrendingHelper.PruneExpiredTrendingFolders(roots, subscribedSet, trendingSet, config.ConsumetTrendingGraceDays, _logger);
        }

        return new ProviderSyncResult(ProviderId, DisplayName, true, totalSynced, $"Consumet synced {totalSynced} episodes across {shows.Length} series ({trendingSet.Count} trending).");
    }

    private static string CleanDirKey(string s)
    {
        var noTag = System.Text.RegularExpressions.Regex.Replace(s, @"\s*\[(?:tvdb|tmdb|imdb)id-[^\]]+\]\s*", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(noTag, @"\s*\(\d{4}\)\s*$", string.Empty).Trim();
    }

    private static string StripStopWords(string s) =>
        string.Join(" ", System.Text.RegularExpressions.Regex.Matches(s.ToLowerInvariant(), "[a-z0-9]+")
            .Select(m => m.Value)
            .Where(w => w is not ("the" or "this" or "a" or "an")));

    private static (Dictionary<string, string> Exact, Dictionary<string, string> Tokens) BuildTvDirectoryIndex(params string[] roots)
    {
        var exact = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var keyBase = CleanDirKey(Path.GetFileName(dir));
                    var norm = new string(keyBase.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                    if (!string.IsNullOrEmpty(norm)) exact.TryAdd(norm, dir);
                    var tok = StripStopWords(keyBase);
                    if (tok.Length >= 20) tokens.TryAdd(tok, dir);
                }
            }
            catch (IOException)
            {
                // Ignore transient FUSE/rclone mount errors during directory indexing.
            }
        }
        return (exact, tokens);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime FetchedUtc, ConsumetWatchResponse Watch)> WatchCache = new();

    /// <inheritdoc />
    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if ((item is not Episode && item is not MediaBrowser.Controller.Entities.Movies.Movie) ||
            string.IsNullOrWhiteSpace(item.Path) ||
            !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(item.Path))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var strmUrl = (await File.ReadAllTextAsync(item.Path, cancellationToken).ConfigureAwait(false)).Trim();
        if (string.IsNullOrWhiteSpace(strmUrl) ||
            (!strmUrl.Contains("consumet-proxy", StringComparison.OrdinalIgnoreCase) &&
             !strmUrl.Contains("/AnimeKai/Stream/consumet/", StringComparison.OrdinalIgnoreCase)))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var isDonghua = IsChineseDonghua(item);
        var origLangCode = isDonghua ? "zho" : "jpn";
        var origLangTitle = isDonghua ? "Chinese (Original)" : "Japanese (Original)";

        var mediaStreams = new List<MediaStream>
        {
            new()
            {
                Type = MediaStreamType.Video,
                Index = 0,
                Codec = "h264",
                Width = 1920,
                Height = 1080,
                IsDefault = true
            },
            new()
            {
                Type = MediaStreamType.Audio,
                Index = 1,
                Codec = "aac",
                Language = origLangCode,
                Title = origLangTitle,
                IsDefault = true
            }
        };

        var cfg = Plugin.Instance?.Configuration;
        var watch = await ConsumetMetadataEnricher.FetchWatchMetadataAsync(_httpClient, strmUrl, cfg?.ConsumetApiUrl, _logger, cancellationToken).ConfigureAwait(false);
        var hasDub = !string.IsNullOrWhiteSpace(watch?.DubUrl);
        var preferDub = !string.Equals(cfg?.ConsumetPreferredAudio, "sub", StringComparison.OrdinalIgnoreCase);
        var defaultSubs = cfg?.ConsumetEnableSubtitlesByDefault == true;

        var subStreams = new List<MediaStream>();
        if (watch?.Subtitles != null)
        {
            var idx = 2;
            foreach (var sub in watch.Subtitles)
            {
                if (string.IsNullOrWhiteSpace(sub.Url))
                {
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(sub.Lang) ? "English" : sub.Lang.Trim();
                var langCode = ConsumetMetadataEnricher.MapSubtitleLanguage(label);
                subStreams.Add(new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Index = idx++,
                    Codec = "vtt",
                    Language = langCode,
                    Title = label,
                    IsExternal = true,
                    DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External,
                    DeliveryUrl = $"/AnimeKai/ConsumetSub?url={Uri.EscapeDataString(sub.Url)}",
                    IsDefault = defaultSubs && string.Equals(langCode, "eng", StringComparison.OrdinalIgnoreCase)
                });
            }
        }

        mediaStreams.AddRange(subStreams);
        var defaultRuntimeTicks = watch?.DurationSeconds is > 0
            ? TimeSpan.FromSeconds(watch.DurationSeconds.Value).Ticks
            : item.RunTimeTicks ?? TimeSpan.FromMinutes(item is MediaBrowser.Controller.Entities.Movies.Movie ? 105 : 24).Ticks;
        if (item.RunTimeTicks is null or <= 0)
        {
            item.RunTimeTicks = defaultRuntimeTicks;
        }

        MediaSourceInfo MakeSource(string suffix, string name, string path, List<MediaStream> streams) => new()
        {
            Id = $"{item.Id:N}_consumet_{suffix}",
            Name = name,
            Path = path,
            Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http,
            Container = strmUrl.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ? "mkv" : "hls",
            Bitrate = 8000000,
            RunTimeTicks = defaultRuntimeTicks,
            IsRemote = true,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = false,
            MediaStreams = streams
        };

        var explicitDub = strmUrl.Contains("category=dub", StringComparison.OrdinalIgnoreCase);
        var explicitSub = strmUrl.Contains("category=sub", StringComparison.OrdinalIgnoreCase);
        var sep = strmUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var sources = new List<MediaSourceInfo>();
        if (explicitDub && hasDub)
        {
            var dubStreams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 1920, Height = 1080, IsDefault = true },
                new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "eng", Title = "English (Dub)", IsDefault = true }
            };
            dubStreams.AddRange(subStreams);
            sources.Add(MakeSource("dub", "English (Dub)", strmUrl, dubStreams));
            RegisterNextEpisodeForPrefetch(item, strmUrl, cfg);
            return sources;
        }

        if (explicitSub || explicitDub || !hasDub)
        {
            YouTubeFanDubMatch? ytDub = null;
            if (!hasDub && _youTubeFanDubService != null && cfg?.EnableYouTubeFanDubFallback == true && item is Episode ep)
            {
                ytDub = await _youTubeFanDubService.ResolveEpisodeAsync(ep, watch?.DurationSeconds, cfg, cancellationToken).ConfigureAwait(false);
            }

            var ytBase = !string.IsNullOrWhiteSpace(cfg?.PublicServerUrl)
                ? cfg!.PublicServerUrl.Trim().TrimEnd('/')
                : (string.IsNullOrWhiteSpace(cfg?.YouTubePluginBaseUrl) ? "http://127.0.0.1:8096" : cfg!.YouTubePluginBaseUrl.Trim().TrimEnd('/'));
            var ytSubs = ytDub != null
                ? new List<MediaStream>
                {
                    new()
                    {
                        Type = MediaStreamType.Subtitle, Index = 10, Codec = "vtt", Language = "eng", Title = "English (YouTube)",
                        IsExternal = true, DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External,
                        DeliveryUrl = $"/api/youtubePlugin/stream/{Uri.EscapeDataString(ytDub.VideoId)}/subtitles/en.vtt",
                        IsDefault = defaultSubs
                    },
                    new()
                    {
                        Type = MediaStreamType.Subtitle, Index = 11, Codec = "vtt", Language = "deu", Title = "Deutsch (YouTube)",
                        IsExternal = true, DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External,
                        DeliveryUrl = $"/api/youtubePlugin/stream/{Uri.EscapeDataString(ytDub.VideoId)}/subtitles/de.vtt",
                        IsDefault = false
                    }
                }
                : new List<MediaStream>();

            var baseMediaStreams = subStreams.Count == 0 && ytDub is { UseAudioMux: true }
                ? mediaStreams.Concat(ytSubs).ToList()
                : mediaStreams;
            var cleanSubUrl = System.Text.RegularExpressions.Regex.Replace(strmUrl, @"[?&]ytDub=[^&]+", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var origSource = MakeSource("sub", origLangTitle, cleanSubUrl, baseMediaStreams);

            MediaSourceInfo? ytMuxSource = null;
            MediaSourceInfo? ytStandaloneSource = null;
            if (ytDub != null)
            {
                var muxSubs = subStreams.Count > 0 ? subStreams : ytSubs;
                if (ytDub.UseAudioMux && cleanSubUrl.Contains("/AnimeKai/Stream/consumet/", StringComparison.OrdinalIgnoreCase))
                {
                    var muxStreams = new List<MediaStream>
                    {
                        new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 1920, Height = 1080, IsDefault = true },
                        new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "eng", Title = "English (YouTube Fan-Dub)", IsDefault = true },
                        new() { Type = MediaStreamType.Audio, Index = 2, Codec = "aac", Language = origLangCode, Title = origLangTitle, IsDefault = false }
                    }.Concat(muxSubs).ToList();
                    var muxSep = cleanSubUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
                    var muxPath = cleanSubUrl.Contains("category=", StringComparison.OrdinalIgnoreCase)
                        ? $"{cleanSubUrl}{muxSep}ytDub={Uri.EscapeDataString(ytDub.VideoId)}"
                        : $"{cleanSubUrl}{muxSep}category=sub&ytDub={Uri.EscapeDataString(ytDub.VideoId)}";
                    ytMuxSource = MakeSource("yt_mux", "English (YouTube Fan-Dub, Muxed)", muxPath, muxStreams);
                }

                if (!string.Equals(cfg?.YouTubeFanDubMode, "AudioMux", StringComparison.OrdinalIgnoreCase))
                {
                    var ytStreams = new List<MediaStream>
                    {
                        new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 3840, Height = 2160, IsDefault = true },
                        new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "eng", Title = "English (YouTube Fan-Dub)", IsDefault = true }
                    }.Concat(ytSubs).ToList();
                    ytStandaloneSource = new MediaSourceInfo
                    {
                        Id = $"{item.Id:N}_yt_fandub_{ytDub.VideoId}",
                        Name = "English (YouTube 4K Fan-Dub)",
                        Path = $"{ytBase}/api/youtubePlugin/stream/{Uri.EscapeDataString(ytDub.VideoId)}/play",
                        Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http,
                        Container = "hls",
                        Bitrate = 12000000,
                        RunTimeTicks = ytDub.DurationSeconds > 0 ? TimeSpan.FromSeconds(ytDub.DurationSeconds).Ticks : defaultRuntimeTicks,
                        IsRemote = true,
                        SupportsDirectPlay = true,
                        SupportsDirectStream = true,
                        SupportsTranscoding = true,
                        SupportsProbing = false,
                        MediaStreams = ytStreams
                    };
                }
            }

            if (preferDub)
            {
                if (ytStandaloneSource != null) sources.Add(ytStandaloneSource);
                if (ytMuxSource != null) sources.Add(ytMuxSource);
                sources.Add(origSource);
            }
            else
            {
                sources.Add(origSource);
                if (ytMuxSource != null) sources.Add(ytMuxSource);
                if (ytStandaloneSource != null) sources.Add(ytStandaloneSource);
            }

            RegisterNextEpisodeForPrefetch(item, cleanSubUrl, cfg);
            return sources;
        }

        var subSource = MakeSource("sub", "Japanese (Sub)", $"{strmUrl}{sep}category=sub", mediaStreams);
        var dubSource = MakeSource("dub", "English (Dub)", $"{strmUrl}{sep}category=dub", new List<MediaStream>
        {
            new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 1920, Height = 1080, IsDefault = true },
            new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "eng", Title = "English (Dub)", IsDefault = true }
        }.Concat(subStreams).ToList());
        sources.Add(preferDub ? dubSource : subSource);
        sources.Add(preferDub ? subSource : dubSource);
        RegisterNextEpisodeForPrefetch(item, strmUrl, cfg);
        return sources;
    }

    private async Task<HttpResponseMessage?> SendWithRetryAsync(string url, int maxAttempts, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            response?.Dispose();
            response = null;
            try
            {
                response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return response;
                }

                var code = (int)response.StatusCode;
                var retryable = code == 429 || code >= 500;
                if (!retryable || attempt == maxAttempts - 1)
                {
                    return response;
                }

                var delayMs = response.Headers.RetryAfter?.Delta is { } retryDelta
                    ? (int)Math.Clamp(retryDelta.TotalMilliseconds, 500, 15000)
                    : (int)(1000 * Math.Pow(2, attempt));
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                response?.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Consumet HTTP request failed for {Url} (attempt {Attempt}/{Max})", url, attempt + 1, maxAttempts);
                if (attempt == maxAttempts - 1)
                {
                    return null;
                }

                await Task.Delay((int)(1000 * Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
            }
        }

        return response;
    }

    internal static string RewriteToSeekableMkvUrl(string streamUrl, string? publicServerUrl)
    {
        if (string.IsNullOrWhiteSpace(publicServerUrl) || string.IsNullOrWhiteSpace(streamUrl)) return streamUrl;
        var match = System.Text.RegularExpressions.Regex.Match(streamUrl, @"^https?://[^/]+/anime/([^/]+)/stream/([^/]+)/master\.m3u8", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? $"{publicServerUrl.Trim().TrimEnd('/')}/AnimeKai/Stream/consumet/{match.Groups[1].Value}/{match.Groups[2].Value}.mkv" : streamUrl;
    }

    private string ResolveTargetDirectory(PluginConfiguration config, string storageRoot)
    {
        if (!string.IsNullOrWhiteSpace(config.ConsumetTargetLibraryPath) && Directory.Exists(config.ConsumetTargetLibraryPath))
            return config.ConsumetTargetLibraryPath;
        if (!string.Equals(config.ConsumetIntegrationMode, "Integrated", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(storageRoot);
            return storageRoot;
        }
        var primaryRoot = AnimeStorageLinker.ResolveTargetTvLibraryRoot(config, _libraryManager);
        if (!string.IsNullOrWhiteSpace(primaryRoot)) return primaryRoot;
        Directory.CreateDirectory(storageRoot);
        return storageRoot;
    }

    private async Task<string?> ResolveWatchStreamUrlAsync(string watchApiUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var res = await SendWithRetryAsync(watchApiUrl, maxAttempts: 3, cancellationToken).ConfigureAwait(false);
            if (res == null || !res.IsSuccessStatusCode) return null;
            var json = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var watch = JsonSerializer.Deserialize<ConsumetWatchResponse>(json);
            if (watch?.Sources == null || watch.Sources.Count == 0) return null;
            var primary = watch.Sources.FirstOrDefault(s => string.Equals(s.Quality, "auto", StringComparison.OrdinalIgnoreCase) || string.Equals(s.Quality, "default", StringComparison.OrdinalIgnoreCase))
                       ?? watch.Sources.FirstOrDefault(s => s.IsM3U8)
                       ?? watch.Sources[0];
            return primary.Url;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not resolve stream URL from Consumet {Url}", watchApiUrl); return null; }
    }

    private async Task<string?> ResolveOrReadEpisodeUrlAsync(
        string strmFile,
        string episodeId,
        string baseUrl,
        string provider,
        string? publicServerUrl,
        CancellationToken cancellationToken)
    {
        string? streamUrl = null;
        var dubCandidate = strmFile.Replace(".strm", " - [English (Dub)].strm", StringComparison.OrdinalIgnoreCase);
        var readTarget = File.Exists(strmFile) ? strmFile : (File.Exists(dubCandidate) ? dubCandidate : null);
        if (readTarget != null)
        {
            var existingUrl = (await File.ReadAllTextAsync(readTarget, cancellationToken).ConfigureAwait(false)).Trim();
            if (!string.IsNullOrWhiteSpace(existingUrl))
            {
                streamUrl = System.Text.RegularExpressions.Regex.Replace(existingUrl, @"[?&]category=(?:sub|dub)$", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!StrmUrlMatchesEpisode(streamUrl, episodeId))
                {
                    _logger.LogInformation("Stale episode id in {File}; re-resolving episode {EpisodeId}.", readTarget, episodeId);
                    streamUrl = null;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(streamUrl))
        {
            var watchUrl = $"{baseUrl}anime/{provider}/watch/{Uri.EscapeDataString(episodeId)}";
            streamUrl = await ResolveWatchStreamUrlAsync(watchUrl, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(streamUrl) &&
                baseUrl.Contains("consumet-proxy", StringComparison.OrdinalIgnoreCase))
            {
                streamUrl = $"{baseUrl}anime/{provider}/stream/{Uri.EscapeDataString(episodeId)}/master.m3u8";
            }
        }

        return string.IsNullOrWhiteSpace(streamUrl)
            ? null
            : RewriteToSeekableMkvUrl(streamUrl, publicServerUrl);
    }

    /// <summary>
    /// Returns true when an existing .strm URL still points at the given Consumet episode id.
    /// Upstream providers rotate episode ids, so stale pointers must be re-resolved instead of reused forever.
    /// </summary>
    internal static bool StrmUrlMatchesEpisode(string? streamUrl, string episodeId)
    {
        if (string.IsNullOrWhiteSpace(streamUrl) || string.IsNullOrWhiteSpace(episodeId))
        {
            return false;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            streamUrl,
            @"consumet/[^/]+/(?<id>[^/?.]+)\.mkv",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            match = System.Text.RegularExpressions.Regex.Match(
                streamUrl,
                @"/stream/(?<id>[^/?.]+)/master\.m3u8",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        if (!match.Success)
        {
            return true;
        }

        return string.Equals(match.Groups["id"].Value, episodeId, StringComparison.OrdinalIgnoreCase);
    }

    internal static string StripCrypticHexSuffix(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        return System.Text.RegularExpressions.Regex.Replace(
            title.Trim(),
            @"\s+(?=[0-9a-f]*\d)[0-9a-f]{5}(?:\s+\d+)?$",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
    }

    private bool IsDismissedByAnyUser(string title)
    {
        if (_dismissalStore == null || string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var key = Services.Recommendations.AiRecommendationService.NormalizeTitleKey(title);
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        return _dismissalStore.GetAllDismissedTitles()
            .Any(d => string.Equals(
                Services.Recommendations.AiRecommendationService.NormalizeTitleKey(d),
                key,
                StringComparison.OrdinalIgnoreCase));
    }

    private static void PruneEmptySeasonAndShowDir(string seasonDir, string showDir, string matchedRealShowDir)
    {
        try
        {
            if (Directory.Exists(seasonDir) &&
                !Directory.EnumerateFiles(seasonDir, "*.strm").Any() &&
                ConsumetEpisodeFallbackEnricher.GetSeasonRealVideoEpisodes(seasonDir).Count == 0)
            {
                var seasonNfo = Path.Combine(seasonDir, "season.nfo");
                if (File.Exists(seasonNfo)) File.Delete(seasonNfo);
                if (!Directory.EnumerateFileSystemEntries(seasonDir).Any())
                {
                    Directory.Delete(seasonDir);
                }
            }

            if (Directory.Exists(showDir) &&
                !string.Equals(showDir, matchedRealShowDir, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(matchedRealShowDir) &&
                !Directory.EnumerateFiles(showDir, "*.strm", SearchOption.AllDirectories).Any() &&
                !Directory.EnumerateFiles(showDir, "*.mkv", SearchOption.AllDirectories).Any() &&
                !Directory.EnumerateFiles(showDir, "*.mp4", SearchOption.AllDirectories).Any())
            {
                Directory.Delete(showDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient lock
        }
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static string EnsureTrailingSlash(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "http://127.0.0.1:3000/";
        return url.EndsWith('/') ? url : url + "/";
    }

    private static bool IsChineseDonghua(BaseItem item)
    {
        var name = (item is Episode ep ? ep.SeriesName ?? ep.Series?.Name : item.Name) ?? string.Empty;
        return name.Contains("King's Avatar", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Quanzhi", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Battle Through the Heavens", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Martial Universe", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Versatile Mage", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Fox Spirit Matchmaker", StringComparison.OrdinalIgnoreCase);
    }

    private void RegisterNextEpisodeForPrefetch(BaseItem item, string strmUrl, PluginConfiguration? cfg)
    {
        if (cfg?.EnableNextEpisodePrefetch == false || item is not Episode ep)
        {
            return;
        }

        var curMatch = System.Text.RegularExpressions.Regex.Match(strmUrl, @"/AnimeKai/Stream/consumet/([^/]+)/([^/?]+)\.mkv", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!curMatch.Success)
        {
            return;
        }

        try
        {
            var (curSeason, curNum) = ResolveSeasonAndEpisode(ep);
            if (curNum <= 0)
            {
                return;
            }

            string? nextStrmPath = null;
            if (ep.SeriesId != Guid.Empty)
            {
                var siblings = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = new[] { ep.SeriesId },
                    IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Episode },
                    Recursive = true
                });

                var candidates = siblings
                    .OfType<Episode>()
                    .Where(e => !string.IsNullOrWhiteSpace(e.Path) && e.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                    .Select(e =>
                    {
                        var (s, n) = ResolveSeasonAndEpisode(e);
                        return new PrefetchCandidate(
                            e.Path!,
                            s,
                            n,
                            e.AirsBeforeSeasonNumber,
                            e.AirsBeforeEpisodeNumber,
                            e.AirsAfterSeasonNumber);
                    });

                nextStrmPath = SelectNextPrefetchStrmPath(
                    candidates,
                    curSeason,
                    curNum,
                    ep.AirsBeforeSeasonNumber,
                    ep.AirsBeforeEpisodeNumber,
                    ep.AirsAfterSeasonNumber);
            }

            if (string.IsNullOrWhiteSpace(nextStrmPath) && !string.IsNullOrWhiteSpace(ep.Path))
            {
                nextStrmPath = FindNextStrmOnDisk(ep.Path, curSeason, curNum);
            }

            if (string.IsNullOrWhiteSpace(nextStrmPath) || !File.Exists(nextStrmPath))
            {
                return;
            }

            var nextStrmUrl = File.ReadAllText(nextStrmPath).Trim();
            var nextMatch = System.Text.RegularExpressions.Regex.Match(nextStrmUrl, @"/AnimeKai/Stream/consumet/([^/]+)/([^/?]+)\.mkv", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!nextMatch.Success)
            {
                return;
            }

            var ytMatch = System.Text.RegularExpressions.Regex.Match(nextStrmUrl, @"[?&]ytDub=([^&]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            MkvDualAudioHelper.RegisterNextEpisode(
                Uri.UnescapeDataString(curMatch.Groups[1].Value),
                Uri.UnescapeDataString(curMatch.Groups[2].Value),
                Uri.UnescapeDataString(nextMatch.Groups[1].Value),
                Uri.UnescapeDataString(nextMatch.Groups[2].Value),
                ytMatch.Success ? Uri.UnescapeDataString(ytMatch.Groups[1].Value) : null);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not register next episode prefetch for {Series} S{S:D2}E{E:D2}", ep.SeriesName, ep.ParentIndexNumber ?? 1, ep.IndexNumber);
        }
    }

    internal static (int Season, int Episode) ResolveSeasonAndEpisode(Episode ep)
    {
        var season = ep.ParentIndexNumber ?? -1;
        var num = ep.IndexNumber ?? 0;
        if (!string.IsNullOrWhiteSpace(ep.Path))
        {
            var m = System.Text.RegularExpressions.Regex.Match(ep.Path, @"S(\d{1,2})E(\d{1,3})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
            {
                if (season < 0 && int.TryParse(m.Groups[1].Value, out var ps)) season = ps;
                if (num <= 0 && int.TryParse(m.Groups[2].Value, out var pe)) num = pe;
            }
            else if (season < 0)
            {
                var sm = System.Text.RegularExpressions.Regex.Match(ep.Path, @"Season\s*0*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (sm.Success && int.TryParse(sm.Groups[1].Value, out var ps)) season = ps;
            }
        }

        return (season >= 0 ? season : 1, num);
    }

    public readonly record struct PrefetchCandidate(
        string Path,
        int Season,
        int Episode,
        int? AirsBeforeSeason = null,
        int? AirsBeforeEpisode = null,
        int? AirsAfterSeason = null);

    public static string? SelectNextPrefetchStrmPath(
        IEnumerable<(string Path, int Season, int Episode)> candidates,
        int curSeason,
        int curNum)
    {
        return SelectNextPrefetchStrmPath(
            candidates.Select(c => new PrefetchCandidate(c.Path, c.Season, c.Episode)),
            curSeason,
            curNum);
    }

    public static string? SelectNextPrefetchStrmPath(
        IEnumerable<PrefetchCandidate> candidates,
        int curSeason,
        int curNum,
        int? curAirsBeforeSeason = null,
        int? curAirsBeforeEpisode = null,
        int? curAirsAfterSeason = null)
    {
        var curKey = GetEffectivePlaybackKey(curSeason, curNum, curAirsBeforeSeason, curAirsBeforeEpisode, curAirsAfterSeason);
        var isUnplacedSpecial = curSeason == 0 && !(curAirsBeforeSeason > 0) && !(curAirsAfterSeason > 0);
        return candidates
            .Where(c => c.Episode > 0)
            .Where(c => !isUnplacedSpecial || c.Season == 0)
            .Select(c => (Candidate: c, Key: GetEffectivePlaybackKey(c.Season, c.Episode, c.AirsBeforeSeason, c.AirsBeforeEpisode, c.AirsAfterSeason)))
            .Where(x => x.Key.CompareTo(curKey) > 0)
            .OrderBy(x => x.Key)
            .Select(x => x.Candidate.Path)
            .FirstOrDefault();
    }

    private static (int EffSeason, int EffEpisode, int SubOrder, int OrigSeason, int OrigEpisode) GetEffectivePlaybackKey(
        int season,
        int episode,
        int? airsBeforeSeason,
        int? airsBeforeEpisode,
        int? airsAfterSeason)
    {
        if (season == 0)
        {
            if (airsBeforeSeason is > 0)
            {
                return (airsBeforeSeason.Value, airsBeforeEpisode ?? 1, 0, 0, episode);
            }

            if (airsAfterSeason is > 0)
            {
                return (airsAfterSeason.Value, int.MaxValue, 2, 0, episode);
            }

            return (0, episode, 1, 0, episode);
        }

        return (season, episode, 1, season, episode);
    }

    public static string? FindNextStrmOnDisk(string currentStrmPath, int curSeason, int curNum)
    {
        var seasonDir = Path.GetDirectoryName(currentStrmPath);
        var showDir = !string.IsNullOrWhiteSpace(seasonDir) ? Path.GetDirectoryName(seasonDir) : null;
        if (string.IsNullOrWhiteSpace(showDir) || !Directory.Exists(showDir))
        {
            return null;
        }

        var candidates = new List<PrefetchCandidate>();
        foreach (var dir in Directory.EnumerateDirectories(showDir))
        {
            var dirName = Path.GetFileName(dir);
            var sm = System.Text.RegularExpressions.Regex.Match(dirName, @"^Season\s*0*(\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!sm.Success || !int.TryParse(sm.Groups[1].Value, out var dirSeason))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*.strm"))
            {
                var em = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file), @"S(\d{1,2})E(\d{1,3})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                int fs;
                int fe;
                if (em.Success &&
                    int.TryParse(em.Groups[1].Value, out fs) &&
                    int.TryParse(em.Groups[2].Value, out fe))
                {
                    // parsed
                }
                else
                {
                    var epOnly = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file), @"(?:^|\D)(\d{1,3})(?:\D|$)");
                    if (!epOnly.Success || !int.TryParse(epOnly.Groups[1].Value, out fe))
                    {
                        continue;
                    }

                    fs = dirSeason;
                }

                var (beforeSeason, beforeEp, afterSeason) = fs == 0 ? ReadSpecialPlacementFromNfo(file) : (null, null, null);
                candidates.Add(new PrefetchCandidate(file, fs, fe, beforeSeason, beforeEp, afterSeason));
            }
        }

        var (curBeforeSeason, curBeforeEp, curAfterSeason) = curSeason == 0 ? ReadSpecialPlacementFromNfo(currentStrmPath) : (null, null, null);
        return SelectNextPrefetchStrmPath(candidates, curSeason, curNum, curBeforeSeason, curBeforeEp, curAfterSeason);
    }

    private static (int? AirsBeforeSeason, int? AirsBeforeEpisode, int? AirsAfterSeason) ReadSpecialPlacementFromNfo(string strmPath)
    {
        try
        {
            var nfoPath = Path.ChangeExtension(strmPath, ".nfo");
            if (!File.Exists(nfoPath))
            {
                return (null, null, null);
            }

            var text = File.ReadAllText(nfoPath);
            int? ParseTag(string tag)
            {
                var m = System.Text.RegularExpressions.Regex.Match(text, $@"<{tag}>\s*(\d+)\s*</{tag}>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : null;
            }

            return (ParseTag("airsbefore_season"), ParseTag("airsbefore_episode"), ParseTag("airsafter_season"));
        }
        catch (IOException)
        {
            return (null, null, null);
        }
    }
}
