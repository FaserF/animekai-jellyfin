using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Jellyfin.Plugin.AnimeKai.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Providers.Consumet;

/// <summary>
/// Provider for Consumet / AniCli HLS Scraper Gateway.
/// Bridges an external self-hosted Consumet container (e.g. gogoanime, zoro, animepahe) to stream any anime series via direct HLS (.m3u8).
/// </summary>
public class ConsumetStreamProvider : IAnimeStreamProvider
{
    private readonly HttpClient _httpClient;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ConsumetStreamProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsumetStreamProvider"/> class.
    /// </summary>
    public ConsumetStreamProvider(HttpClient httpClient, ILibraryManager libraryManager, ILogger<ConsumetStreamProvider> logger)
    {
        _httpClient = httpClient;
        _libraryManager = libraryManager;
        _logger = logger;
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
        var trendingSlugs = config.EnableConsumetTrending
            ? await ConsumetTrendingHelper.FetchTrendingSlugsAsync(_httpClient, baseUrl, provider, config.ConsumetTrendingFeed, config.ConsumetTrendingLimit, _logger, cancellationToken).ConfigureAwait(false)
            : new List<string>();
        var trendingSet = new HashSet<string>(trendingSlugs, StringComparer.OrdinalIgnoreCase);
        var shows = subscribedShows.Concat(trendingSlugs).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (shows.Length == 0)
        {
            return new ProviderSyncResult(ProviderId, DisplayName, true, 0, "Consumet enabled, but no subscribed or trending shows configured.");
        }

        var targetBaseDir = ResolveTargetDirectory(config, context.StorageRoot);
        Directory.CreateDirectory(targetBaseDir);

        var totalSynced = 0;
        var isLocalProxy = baseUrl.Contains("consumet-proxy", StringComparison.OrdinalIgnoreCase) ||
                           baseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                           baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase);
        using var gate = new SemaphoreSlim(isLocalProxy ? 4 : 2, isLocalProxy ? 4 : 2);
        var completed = 0;

        var tasks = shows.Select(async (showSlug, i) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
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

                    var rawShowTitle = info.GetPrimaryTitle();
                    var specialSynced = await AnimeStorageMigration.TrySyncSpecialsToExistingSeriesAsync(
                        _libraryManager,
                        info,
                        rawShowTitle,
                        showSlug,
                        null,
                        (strmPath, epId) => ResolveOrReadEpisodeUrlAsync(strmPath, epId, baseUrl, provider, config.PublicServerUrl, cancellationToken),
                        _logger,
                        cancellationToken).ConfigureAwait(false);
                    if (specialSynced >= 0)
                    {
                        Interlocked.Add(ref totalSynced, specialSynced);
                        return;
                    }

                    var tvRoots = new[] { AnimeStorageLinker.ResolveTvStorageRoot(targetBaseDir), targetBaseDir, "/data/tv" };
                    var (showTitle, seasonNumber, episodeOffset, isDynamicSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(rawShowTitle, showSlug, null, tvRoots);
                    var safeTitle = Sanitize(showTitle);
                    var resolvedTvRoot = string.Equals(targetBaseDir, context.StorageRoot, StringComparison.OrdinalIgnoreCase)
                        ? AnimeStorageLinker.ResolveTvStorageRoot(targetBaseDir)
                        : targetBaseDir;
                    static string ResolveShowDir(string tvRoot, string title)
                    {
                        var exactTv = Path.Combine("/data/tv", title);
                        if (Directory.Exists(exactTv)) return exactTv;
                        var exactRoot = Path.Combine(tvRoot, title);
                        if (Directory.Exists(exactRoot)) return exactRoot;
                        var norm = new string(title.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                        foreach (var root in new[] { "/data/tv", tvRoot })
                        {
                            if (!Directory.Exists(root)) continue;
                            foreach (var dir in Directory.EnumerateDirectories(root))
                            {
                                var nameNoYear = System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(dir), @"\s*\(\d{4}\)\s*$", string.Empty);
                                if (new string(nameNoYear.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant() == norm) return dir;
                            }
                        }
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

                    static bool CheckNeedsEnrich(string tvDir, string movieDir)
                    {
                        var tvNfo = Path.Combine(tvDir, "tvshow.nfo");
                        var mvNfo = Path.Combine(movieDir, "movie.nfo");
                        var nfo = File.Exists(mvNfo) ? mvNfo : tvNfo;
                        if (!File.Exists(nfo))
                        {
                            return true;
                        }

                        var txt = File.ReadAllText(nfo);
                        return string.IsNullOrWhiteSpace(txt) ||
                               txt.Contains("Streamed via HiAnime / Consumet HLS Gateway", StringComparison.OrdinalIgnoreCase) ||
                               txt.Contains("<plot />", StringComparison.OrdinalIgnoreCase) ||
                               txt.Contains("<lockdata>false</lockdata>", StringComparison.OrdinalIgnoreCase) ||
                               (!txt.Contains("<imdbid>", StringComparison.OrdinalIgnoreCase) &&
                                !txt.Contains("<tmdbid>", StringComparison.OrdinalIgnoreCase) &&
                                !txt.Contains("type=\"imdb\"", StringComparison.OrdinalIgnoreCase) &&
                                !txt.Contains("type=\"tmdb\"", StringComparison.OrdinalIgnoreCase));
                    }

                    var needsEnrich = CheckNeedsEnrich(probeTvDir, probeMovieDir);
                    EnrichedSeriesMeta? enriched = (needsEnrich || seasonNumber > 1 || episodeOffset > 0)
                        ? await ConsumetMetadataEnricher.FetchAsync(_httpClient, rawShowTitle, _logger, cancellationToken).ConfigureAwait(false)
                        : null;

                    if (enriched != null)
                    {
                        var (dynTitle, dynSeason, dynOffset, dynSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(rawShowTitle, showSlug, enriched, tvRoots);
                        if (dynSpecial && info.Episodes.Count > 6 &&
                            !rawShowTitle.Contains("OVA", StringComparison.OrdinalIgnoreCase) &&
                            !rawShowTitle.Contains("Special", StringComparison.OrdinalIgnoreCase))
                        {
                            dynSpecial = false;
                            dynSeason = enriched.SequelNumber is >= 2 ? enriched.SequelNumber.Value : 2;
                        }

                        showTitle = dynTitle;
                        seasonNumber = dynSeason;
                        episodeOffset = dynOffset;
                        isDynamicSpecial = dynSpecial;
                        safeTitle = Sanitize(showTitle);
                        probeTvDir = ResolveShowDir(resolvedTvRoot, safeTitle);
                        probeMovieDir = ResolveMovieDir(moviesRoot, safeTitle);
                        needsEnrich = CheckNeedsEnrich(probeTvDir, probeMovieDir);
                    }

                    var isMovie = string.Equals(info.Type, "MOVIE", StringComparison.OrdinalIgnoreCase) ||
                                  enriched?.IsMovie == true ||
                                  (info.Episodes.Count <= 2 && AnimeStorageMigration.IsMovieHint($"{showTitle} {showSlug}"));

                    var displayShowTitle = seasonNumber > 1 ? showTitle : (enriched?.Title ?? showTitle);
                    var showPlot = !string.IsNullOrWhiteSpace(enriched?.Plot) ? enriched.Plot : (info.Description ?? string.Empty);
                    var showGenres = enriched?.Genres.Count > 0 ? enriched.Genres : info.Genres;
                    var showPoster = enriched?.PosterUrl ?? info.Image ?? info.Cover;
                    var showBanner = enriched?.BannerUrl;

                    var targetShowDir = isMovie ? probeMovieDir : probeTvDir;
                    var existedBefore = Directory.Exists(targetShowDir);
                    Directory.CreateDirectory(targetShowDir);
                    ConsumetTrendingHelper.UpdateTrendingMarker(targetShowDir, showSlug, subscribedSet.Contains(showSlug), existedBefore);
                    var nfoPath = Path.Combine(targetShowDir, isMovie ? "movie.nfo" : "tvshow.nfo");
                    if ((needsEnrich && seasonNumber == 1 && episodeOffset == 0) || !File.Exists(nfoPath))
                    {
                        var content = isMovie
                            ? AnimeStorageLinker.BuildMovieNfo(displayShowTitle, showPlot, enriched?.OriginalTitle ?? showTitle, showGenres, enriched?.Studio, showPoster, enriched?.ImdbId, enriched?.Rating, enriched?.TmdbId)
                            : AnimeStorageLinker.BuildTvShowNfo(displayShowTitle, showPlot, enriched?.OriginalTitle ?? showTitle, showGenres, enriched?.Studio, showPoster, enriched?.TvdbId, enriched?.ImdbId, enriched?.Rating, enriched?.TmdbId);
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
                            Interlocked.Increment(ref totalSynced);
                        }

                        return;
                    }

                    var seasonFolder = $"Season {seasonNumber:D2}";
                    var targetSeasonDir = Path.Combine(targetShowDir, seasonFolder);
                    Directory.CreateDirectory(targetSeasonDir);
                    var writeDir = targetSeasonDir;

                    foreach (var ep in info.Episodes)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var rawEpTitle = string.IsNullOrWhiteSpace(ep.Title) ? $"Episode {ep.Number}" : ep.Title;
                        var effectiveEpNum = ep.Number + episodeOffset;
                        EnrichedEpisodeMeta? epMeta = null;
                        if (enriched?.Episodes.TryGetValue(ep.Number, out epMeta) != true && effectiveEpNum != ep.Number)
                        {
                            enriched?.Episodes.TryGetValue(effectiveEpNum, out epMeta);
                        }

                        var epTitle = !string.IsNullOrWhiteSpace(epMeta?.Title) ? epMeta.Title : rawEpTitle;
                        var fileNameBase = $"{safeTitle} - S{seasonNumber:D2}E{effectiveEpNum:D2} - {Sanitize(rawEpTitle)}";

                        var strmFile = Path.Combine(writeDir, $"{fileNameBase}.strm");
                        var nfoFile = Path.Combine(writeDir, $"{fileNameBase}.nfo");

                        var streamUrl = await ResolveOrReadEpisodeUrlAsync(strmFile, ep.Id, baseUrl, provider, config.PublicServerUrl, cancellationToken).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(streamUrl))
                        {
                            continue;
                        }

                        await ConsumetMetadataEnricher.WriteMultiVersionStrmAsync(writeDir, fileNameBase, streamUrl, hasDub, cancellationToken).ConfigureAwait(false);

                        var dubNfo = Path.Combine(writeDir, $"{fileNameBase} - [English (Dub)].nfo");
                        var subNfo = Path.Combine(writeDir, $"{fileNameBase} - [Japanese (Sub)].nfo");
                        var needNfoWrite = enriched != null || !File.Exists(nfoFile) ||
                            (hasDub && (!File.Exists(dubNfo) || !File.Exists(subNfo) ||
                             !File.ReadAllText(subNfo).Contains("<lockdata>true</lockdata>", StringComparison.OrdinalIgnoreCase)));
                        if (needNfoWrite)
                        {
                            var epNfo = (enriched == null && File.Exists(nfoFile))
                                ? await File.ReadAllTextAsync(nfoFile, cancellationToken).ConfigureAwait(false)
                                : AnimeStorageLinker.BuildEpisodeNfo(
                                    epTitle,
                                    displayShowTitle,
                                    seasonNumber,
                                    effectiveEpNum,
                                    !string.IsNullOrWhiteSpace(epMeta?.Overview) ? epMeta.Overview : (ep.Description ?? showPlot),
                                    !string.IsNullOrWhiteSpace(epMeta?.ImageUrl) ? epMeta.ImageUrl : (ep.Image ?? showPoster),
                                    rating: epMeta?.Rating ?? enriched?.Rating,
                                    aired: epMeta?.AirDate);

                            if (hasDub)
                            {
                                await AnimeStorageLinker.WriteIfChangedAsync(dubNfo, epNfo, cancellationToken).ConfigureAwait(false);
                                await AnimeStorageLinker.WriteIfChangedAsync(subNfo, epNfo, cancellationToken).ConfigureAwait(false);
                                if (File.Exists(nfoFile)) File.Delete(nfoFile);
                            }
                            else
                            {
                                await AnimeStorageLinker.WriteIfChangedAsync(nfoFile, epNfo, cancellationToken).ConfigureAwait(false);
                            }
                        }

                        Interlocked.Increment(ref totalSynced);
                    }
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
                Language = "jpn",
                Title = "Japanese (Original)",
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
        if (explicitDub)
        {
            var dubStreams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 1920, Height = 1080, IsDefault = true },
                new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "eng", Title = "English (Dub)", IsDefault = true }
            };
            dubStreams.AddRange(subStreams);
            sources.Add(MakeSource("dub", "English (Dub)", strmUrl, dubStreams));
            return sources;
        }

        if (explicitSub || !hasDub)
        {
            sources.Add(MakeSource("sub", "Japanese (Sub)", strmUrl, mediaStreams));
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
}
