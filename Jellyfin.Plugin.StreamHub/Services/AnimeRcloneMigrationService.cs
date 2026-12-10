using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Models;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Scans Google Drive rclone / cloud_pool directories for anime series &amp; movies,
/// compares local quality &amp; languages against AnimeKai HLS (.strm), supports Dry-Run
/// reporting with warnings, and performs confirmed storage migration.
/// </summary>
public class AnimeRcloneMigrationService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".ts", ".webm" };

    private static readonly Regex SeasonEpRegex = new(@"S(?<s>\d{1,2})E(?<e>\d{1,3})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILibraryManager _libraryManager;
    private readonly IAnimeSyncService _syncService;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AnimeRcloneMigrationService> _logger;
    private static readonly ConcurrentDictionary<string, MigrationReport> _plans = new(StringComparer.Ordinal);
    private static string? _latestPlanId;

    public AnimeRcloneMigrationService(
        ILibraryManager libraryManager,
        IAnimeSyncService syncService,
        HttpClient httpClient,
        ILogger<AnimeRcloneMigrationService> logger)
    {
        _libraryManager = libraryManager;
        _syncService = syncService;
        _httpClient = httpClient;
        _logger = logger;
    }

    public MigrationReport? GetLatestReport() =>
        _latestPlanId != null && _plans.TryGetValue(_latestPlanId, out var r) ? r : null;

    public async Task<MigrationReport> RunDryRunAsync(MigrationDryRunRequest request, CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var sourceRoot = string.IsNullOrWhiteSpace(request.SourceRoot) ? "/data/cloud_pool" : request.SourceRoot.TrimEnd('/');
        var targetRoot = _syncService.ResolveDedicatedStorageRoot();
        var baseUrl = EnsureTrailingSlash(config.ConsumetApiUrl);
        var provider = string.IsNullOrWhiteSpace(config.ConsumetProvider) ? "hianime" : config.ConsumetProvider.ToLowerInvariant();

        var report = new MigrationReport
        {
            PlanId = Guid.NewGuid().ToString("N")[..12],
            CreatedUtc = DateTime.UtcNow,
            DryRun = true,
            SourceRoot = sourceRoot,
            TargetRoot = targetRoot
        };

        if (string.IsNullOrWhiteSpace(baseUrl) || baseUrl.Contains("api.consumet.org", StringComparison.OrdinalIgnoreCase))
        {
            report.Errors.Add("ConsumetApiUrl is not configured to a valid consumet-proxy instance.");
            return report;
        }

        var candidates = DiscoverCloudPoolAnime(sourceRoot, request.IncludeSeries, request.IncludeMovies);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var titlePlan = await AnalyzeCandidateAsync(candidate, baseUrl, provider, targetRoot, cancellationToken).ConfigureAwait(false);
                report.Titles.Add(titlePlan);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Migration dry-run failed for {Title}", candidate.Title);
                report.Errors.Add($"{candidate.Title}: {ex.Message}");
            }
        }

        RecalculateSummary(report);
        _plans[report.PlanId] = report;
        _latestPlanId = report.PlanId;
        return report;
    }

    public async Task<MigrationReport> ExecuteMigrationAsync(MigrationExecuteRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.ConfirmDelete)
        {
            throw new InvalidOperationException("ConfirmDelete must be true to execute migration and delete source files.");
        }

        if (string.IsNullOrWhiteSpace(request.PlanId) || !_plans.TryGetValue(request.PlanId, out var dryReport))
        {
            throw new KeyNotFoundException($"Migration plan '{request.PlanId}' was not found. Run DryRun first.");
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var baseUrl = EnsureTrailingSlash(config.ConsumetApiUrl);
        var provider = string.IsNullOrWhiteSpace(config.ConsumetProvider) ? "hianime" : config.ConsumetProvider.ToLowerInvariant();
        var overrides = new HashSet<string>(request.OverrideKeys ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var titleFilter = request.TitleKeys is { Count: > 0 }
            ? new HashSet<string>(request.TitleKeys, StringComparer.OrdinalIgnoreCase)
            : null;

        var execReport = new MigrationReport
        {
            PlanId = dryReport.PlanId,
            CreatedUtc = DateTime.UtcNow,
            DryRun = false,
            SourceRoot = dryReport.SourceRoot,
            TargetRoot = dryReport.TargetRoot
        };

        var subscribedSlugs = (config.ConsumetSubscribedShows ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var anyMigrated = false;
        var verifiedSlugs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var title in dryReport.Titles)
        {
            if (titleFilter != null && !titleFilter.Contains(title.Key))
            {
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var clonedTitle = CloneTitlePlan(title);
            execReport.Titles.Add(clonedTitle);

            var titleOverride = overrides.Contains(title.Key);
            var migratedForTitle = 0;

            foreach (var item in clonedTitle.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var isApproved = item.Decision == MigrationDecision.Eligible ||
                                 (item.Decision == MigrationDecision.WarnBetterQuality && (titleOverride || overrides.Contains(item.ItemKey)));
                if (!isApproved || string.IsNullOrWhiteSpace(item.ConsumetEpisodeId) || string.IsNullOrWhiteSpace(item.TargetStrmPath))
                {
                    continue;
                }

                var strmUrl = ConsumetMetadataEnricher.BuildConsumetStrmUrl(item.ConsumetEpisodeId, baseUrl, provider, config.PublicServerUrl);
                var verifyKey = $"{title.ConsumetSlug ?? title.Key}:S{item.SeasonNumber:D2}";
                if (!verifiedSlugs.TryGetValue(verifyKey, out var reachable))
                {
                    reachable = await VerifyStreamReachableAsync(item.ConsumetEpisodeId, baseUrl, provider, cancellationToken).ConfigureAwait(false);
                    verifiedSlugs[verifyKey] = reachable;
                }
                if (!reachable)
                {
                    execReport.Errors.Add($"Stream verification failed for {title.Title} S{item.SeasonNumber:D2}E{item.EpisodeNumber:D2}; source preserved.");
                    continue;
                }

                var targetDir = Path.GetDirectoryName(item.TargetStrmPath)!;
                Directory.CreateDirectory(targetDir);
                var fileBase = Path.GetFileNameWithoutExtension(item.TargetStrmPath);
                await ConsumetMetadataEnricher.WriteMultiVersionStrmAsync(targetDir, fileBase, strmUrl, item.AnimeKaiHasDub, cancellationToken).ConfigureAwait(false);

                if (File.Exists(item.LocalPath))
                {
                    try
                    {
                        DeleteSourceWithSidecars(item.LocalPath, title.SourceDir);
                        execReport.Summary.DeletedSourceFiles++;
                        execReport.Summary.FreedBytes += item.SizeBytes;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Failed to delete source file {Path}", item.LocalPath);
                        execReport.Errors.Add($"Delete failed for {item.LocalPath}: {ex.Message}");
                    }
                }

                item.Decision = MigrationDecision.AlreadyMigrated;
                migratedForTitle++;
                execReport.Summary.MigratedItems++;
                anyMigrated = true;
            }

            if (migratedForTitle > 0 && !string.IsNullOrWhiteSpace(title.ConsumetSlug))
            {
                subscribedSlugs.Add(title.ConsumetSlug);
                try
                {
                    CopyArtworkAndNfoIfMissing(title.SourceDir, title.TargetDir, title.MediaType == "Movie");
                    CleanupEmptyDirectories(title.SourceDir);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Post-migration cleanup failed for {Dir}", title.SourceDir);
                    execReport.Errors.Add($"Cleanup warning for {title.Title}: {ex.Message}");
                }
            }
        }

        if (anyMigrated)
        {
            config.ConsumetSubscribedShows = string.Join(",", subscribedSlugs.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
            Plugin.Instance?.SaveConfiguration();
            if (config.AutoRegisterLibraryPath)
            {
                AnimeStorageLinker.EnsureStoragePathInLibrary(_libraryManager, dryReport.TargetRoot, _logger);
            }
        }

        RecalculateSummary(execReport);
        if (titleFilter == null)
        {
            _plans[execReport.PlanId] = execReport;
        }
        _latestPlanId = execReport.PlanId;
        return execReport;
    }

    private List<CandidateTitle> DiscoverCloudPoolAnime(string sourceRoot, bool includeSeries, bool includeMovies)
    {
        var results = new List<CandidateTitle>();
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Movie },
            Recursive = true
        });

        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var isSeries = item is Series;
            var isMovie = item is Movie;
            if ((isSeries && !includeSeries) || (isMovie && !includeMovies)) continue;
            if (string.IsNullOrWhiteSpace(item.Path)) continue;

            var cloudDir = ResolveCloudPoolDir(item.Path, sourceRoot, isMovie);
            if (string.IsNullOrWhiteSpace(cloudDir) || !Directory.Exists(cloudDir) || !seenDirs.Add(cloudDir)) continue;

            var nfoPath = Path.Combine(cloudDir, isMovie ? "movie.nfo" : "tvshow.nfo");
            var nfoContent = File.Exists(nfoPath) ? File.ReadAllText(nfoPath) : null;
            var hasAnimeId = item.ProviderIds.Keys.Any(k =>
                k.Contains("AniList", StringComparison.OrdinalIgnoreCase) ||
                k.Contains("AniDB", StringComparison.OrdinalIgnoreCase) ||
                k.Contains("MAL", StringComparison.OrdinalIgnoreCase));

            if (!AnimeQualityComparer.IsAnime(item.Genres, item.Tags, nfoContent, hasAnimeId))
            {
                continue;
            }

            results.Add(new CandidateTitle(
                item,
                item.Name ?? Path.GetFileName(cloudDir),
                isMovie ? "Movie" : "Series",
                cloudDir,
                item.GetProviderId(MetadataProvider.Tvdb),
                item.GetProviderId(MetadataProvider.Tmdb)));
        }

        return results.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<TitleMigrationPlan> AnalyzeCandidateAsync(
        CandidateTitle candidate,
        string baseUrl,
        string provider,
        string targetRoot,
        CancellationToken cancellationToken)
    {
        var cleanTitle = Regex.Replace(candidate.Title, @"\s*\(\d{4}\)\s*(\[.*\])?$", string.Empty).Trim();
        var isMovie = candidate.MediaType == "Movie";
        var targetSubRoot = isMovie ? AnimeStorageLinker.ResolveMoviesStorageRoot(targetRoot) : AnimeStorageLinker.ResolveTvStorageRoot(targetRoot);
        var safeTitle = Sanitize(cleanTitle);
        var existingFolder = !isMovie ? AnimeSeasonMapper.MatchExistingFolderName(cleanTitle, new[] { targetSubRoot }) : null;
        var targetFolderName = !string.IsNullOrWhiteSpace(existingFolder) ? existingFolder : safeTitle;

        var plan = new TitleMigrationPlan
        {
            Key = $"{candidate.MediaType.ToLowerInvariant()}:{SeerrBridgeService.ToSlug(cleanTitle)}",
            Title = candidate.Title,
            MediaType = candidate.MediaType,
            TvdbId = candidate.TvdbId,
            TmdbId = candidate.TmdbId,
            SourceDir = candidate.CloudDir,
            TargetDir = Path.Combine(targetSubRoot, targetFolderName)
        };

        var slug = await SearchConsumetSlugAsync(baseUrl, provider, cleanTitle, cancellationToken).ConfigureAwait(false);
        plan.ConsumetSlug = slug;

        ConsumetAnimeInfo? info = null;
        var hasSub = false;
        var hasDub = false;
        if (!string.IsNullOrWhiteSpace(slug))
        {
            info = await FetchAnimeInfoAsync(baseUrl, provider, slug, cancellationToken).ConfigureAwait(false);
            if (info?.Episodes != null && info.Episodes.Count > 0)
            {
                hasSub = true;
                var watchMeta = await ConsumetMetadataEnricher.FetchWatchMetadataAsync(
                    _httpClient,
                    ConsumetMetadataEnricher.BuildConsumetStrmUrl(info.Episodes[0].Id, baseUrl, provider, null),
                    baseUrl,
                    _logger,
                    cancellationToken).ConfigureAwait(false);
                hasDub = !string.IsNullOrWhiteSpace(watchMeta?.DubUrl);
            }
        }

        plan.AnimeKaiHasSub = hasSub;
        plan.AnimeKaiHasDub = hasDub;

        var localVideos = Directory.EnumerateFiles(candidate.CloudDir, "*.*", SearchOption.AllDirectories)
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var epLookup = BuildEpisodeLookup(candidate.Item);
        var seasonCache = new Dictionary<int, ConsumetAnimeInfo?>();

        foreach (var videoPath in localVideos)
        {
            var fi = new FileInfo(videoPath);
            var (seasonNum, epNum) = ParseSeasonAndEpisode(videoPath, isMovie);
            epLookup.TryGetValue((seasonNum, epNum), out var jfStreams);
            var quality = AnimeQualityComparer.InspectQuality(videoPath, fi.Length, jfStreams);

            ConsumetEpisode? matchedEp = null;
            if (info?.Episodes != null)
            {
                if (isMovie)
                {
                    matchedEp = info.Episodes.FirstOrDefault();
                }
                else if (seasonNum <= 1)
                {
                    matchedEp = info.Episodes.FirstOrDefault(e => e.Number == epNum);
                }
                else
                {
                    if (!seasonCache.TryGetValue(seasonNum, out var seasonInfo))
                    {
                        var sSlug = await SearchConsumetSlugAsync(baseUrl, provider, $"{cleanTitle} Season {seasonNum}", cancellationToken).ConfigureAwait(false);
                        seasonInfo = !string.IsNullOrWhiteSpace(sSlug) ? await FetchAnimeInfoAsync(baseUrl, provider, sSlug, cancellationToken).ConfigureAwait(false) : null;
                        seasonCache[seasonNum] = seasonInfo;
                    }
                    matchedEp = seasonInfo?.Episodes?.FirstOrDefault(e => e.Number == epNum);
                }
            }

            var (decision, warning) = AnimeQualityComparer.CompareWithAnimeKai(quality, matchedEp != null, hasSub, hasDub);
            var targetStrm = isMovie
                ? Path.Combine(plan.TargetDir, $"{safeTitle}.strm")
                : Path.Combine(plan.TargetDir, $"Season {seasonNum:D2}", $"{safeTitle} - S{seasonNum:D2}E{epNum:D2}.strm");

            if (decision == MigrationDecision.Eligible)
            {
                plan.EligibleCount++;
                plan.ReclaimableBytes += fi.Length;
            }
            else if (decision == MigrationDecision.WarnBetterQuality)
            {
                plan.WarnedCount++;
                if (!string.IsNullOrWhiteSpace(warning) && !plan.Warnings.Contains(warning))
                {
                    plan.Warnings.Add(warning);
                }
            }
            else if (decision == MigrationDecision.NotFound)
            {
                plan.NotFoundCount++;
            }

            plan.Items.Add(new EpisodeMigrationItem
            {
                ItemKey = $"{plan.Key}:S{seasonNum:D2}E{epNum:D2}",
                SeasonNumber = seasonNum,
                EpisodeNumber = epNum,
                LocalPath = videoPath,
                SizeBytes = fi.Length,
                LocalQuality = quality,
                ConsumetEpisodeId = matchedEp?.Id,
                AnimeKaiHasSub = hasSub,
                AnimeKaiHasDub = hasDub,
                Decision = decision,
                WarningReason = warning,
                TargetStrmPath = targetStrm
            });
        }

        return plan;
    }

    private async Task<string?> SearchConsumetSlugAsync(string baseUrl, string provider, string query, CancellationToken cancellationToken)
    {
        var url = $"{baseUrl}anime/{provider}/search/{Uri.EscapeDataString(query)}";
        using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return null;

        var normQuery = NormalizeTitle(query);
        string? firstId = null;
        foreach (var item in results.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) continue;
            firstId ??= id;
            if (!string.IsNullOrWhiteSpace(title) && NormalizeTitle(title) == normQuery)
            {
                return id;
            }
        }

        return firstId;
    }

    private async Task<ConsumetAnimeInfo?> FetchAnimeInfoAsync(string baseUrl, string provider, string slug, CancellationToken cancellationToken)
    {
        var url = $"{baseUrl}anime/{provider}/info/{Uri.EscapeDataString(slug)}";
        using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ConsumetAnimeInfo>(json);
    }

    private async Task<bool> VerifyStreamReachableAsync(string episodeId, string baseUrl, string provider, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{baseUrl}anime/{provider}/watch/{Uri.EscapeDataString(episodeId)}?category=sub";
            using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Stream verification request failed for {EpisodeId}", episodeId);
            return false;
        }
    }

    private Dictionary<(int Season, int Episode), IReadOnlyList<MediaStream>> BuildEpisodeLookup(BaseItem item)
    {
        var map = new Dictionary<(int, int), IReadOnlyList<MediaStream>>();
        if (item is Movie movie)
        {
            map[(0, 1)] = movie.GetMediaStreams();
            return map;
        }

        if (item is Series series)
        {
            var eps = _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { series.Id },
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                Recursive = true
            });
            foreach (var ep in eps.OfType<Episode>())
            {
                var s = ep.ParentIndexNumber ?? 1;
                var e = ep.IndexNumber ?? 0;
                if (e > 0) map[(s, e)] = ep.GetMediaStreams();
            }
        }

        return map;
    }

    private static string? ResolveCloudPoolDir(string itemPath, string sourceRoot, bool isMovie)
    {
        if (itemPath.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase))
        {
            return isMovie && File.Exists(itemPath) ? Path.GetDirectoryName(itemPath) : itemPath;
        }

        var dirPath = isMovie && File.Exists(itemPath) ? Path.GetDirectoryName(itemPath) : itemPath;
        if (string.IsNullOrWhiteSpace(dirPath)) return null;
        var folderName = Path.GetFileName(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var candidate = Path.Combine(sourceRoot, isMovie ? "movies" : "tv", folderName);
        return Directory.Exists(candidate) ? candidate : null;
    }

    private static (int Season, int Episode) ParseSeasonAndEpisode(string path, bool isMovie)
    {
        if (isMovie) return (0, 1);
        var m = SeasonEpRegex.Match(Path.GetFileName(path));
        if (m.Success && int.TryParse(m.Groups["s"].Value, out var s) && int.TryParse(m.Groups["e"].Value, out var e))
        {
            return (s, e);
        }

        return (1, 1);
    }

    private static void DeleteSourceWithSidecars(string videoPath, string stopRoot)
    {
        var dir = Path.GetDirectoryName(videoPath);
        var baseName = Path.GetFileNameWithoutExtension(videoPath);
        File.Delete(videoPath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            foreach (var sidecar in new[] { $"{baseName}.nfo", $"{baseName}-thumb.jpg", $"{baseName}.srt", $"{baseName}.ass" })
            {
                var p = Path.Combine(dir, sidecar);
                if (File.Exists(p)) File.Delete(p);
            }
        }
    }

    private static void CopyArtworkAndNfoIfMissing(string sourceDir, string targetDir, bool isMovie)
    {
        Directory.CreateDirectory(targetDir);
        var files = new[] { isMovie ? "movie.nfo" : "tvshow.nfo", "poster.jpg", "folder.jpg", "backdrop.jpg", "fanart.jpg", "banner.jpg", "clearlogo.png" };
        foreach (var f in files)
        {
            var src = Path.Combine(sourceDir, f);
            var dst = Path.Combine(targetDir, f);
            if (File.Exists(src) && !File.Exists(dst))
            {
                File.Copy(src, dst, overwrite: false);
            }
        }
    }

    private static void CleanupEmptyDirectories(string rootDir)
    {
        if (!Directory.Exists(rootDir)) return;
        foreach (var sub in Directory.GetDirectories(rootDir))
        {
            if (!Directory.EnumerateFileSystemEntries(sub).Any())
            {
                Directory.Delete(sub);
            }
        }

        if (!Directory.EnumerateFiles(rootDir, "*.*", SearchOption.AllDirectories)
                .Any(f => VideoExtensions.Contains(Path.GetExtension(f))))
        {
            Directory.Delete(rootDir, recursive: true);
        }
    }

    private static void RecalculateSummary(MigrationReport report)
    {
        report.Summary.TotalAnimeTitles = report.Titles.Count;
        report.Summary.EligibleItems = report.Titles.Sum(t => t.EligibleCount);
        report.Summary.WarnedItems = report.Titles.Sum(t => t.WarnedCount);
        report.Summary.NotFoundItems = report.Titles.Sum(t => t.NotFoundCount);
        report.Summary.AlreadyMigratedItems = report.Titles.Sum(t => t.AlreadyMigratedCount);
        report.Summary.TotalReclaimableBytes = report.Titles.Sum(t => t.ReclaimableBytes);
    }

    private static TitleMigrationPlan CloneTitlePlan(TitleMigrationPlan src) => new()
    {
        Key = src.Key,
        Title = src.Title,
        MediaType = src.MediaType,
        TvdbId = src.TvdbId,
        TmdbId = src.TmdbId,
        SourceDir = src.SourceDir,
        TargetDir = src.TargetDir,
        ConsumetSlug = src.ConsumetSlug,
        AnimeKaiHasSub = src.AnimeKaiHasSub,
        AnimeKaiHasDub = src.AnimeKaiHasDub,
        ReclaimableBytes = src.ReclaimableBytes,
        EligibleCount = src.EligibleCount,
        WarnedCount = src.WarnedCount,
        NotFoundCount = src.NotFoundCount,
        AlreadyMigratedCount = src.AlreadyMigratedCount,
        Warnings = new List<string>(src.Warnings),
        Items = src.Items.Select(i => new EpisodeMigrationItem
        {
            ItemKey = i.ItemKey,
            SeasonNumber = i.SeasonNumber,
            EpisodeNumber = i.EpisodeNumber,
            LocalPath = i.LocalPath,
            SizeBytes = i.SizeBytes,
            LocalQuality = i.LocalQuality,
            ConsumetEpisodeId = i.ConsumetEpisodeId,
            AnimeKaiHasSub = i.AnimeKaiHasSub,
            AnimeKaiHasDub = i.AnimeKaiHasDub,
            Decision = i.Decision,
            WarningReason = i.WarningReason,
            TargetStrmPath = i.TargetStrmPath
        }).ToList()
    };

    private static string NormalizeTitle(string input) =>
        new string(input.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static string EnsureTrailingSlash(string? url) =>
        string.IsNullOrWhiteSpace(url) ? string.Empty : (url.EndsWith('/') ? url : url + "/");

    private static string Sanitize(string name) =>
        string.Join("_", name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();

    private sealed record CandidateTitle(BaseItem Item, string Title, string MediaType, string CloudDir, string? TvdbId, string? TmdbId);
}
