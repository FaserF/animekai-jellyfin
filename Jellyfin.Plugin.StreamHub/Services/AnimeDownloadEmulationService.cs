using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Jellyfin.Plugin.StreamHub.Providers;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Jellyfin.Plugin.StreamHub.Providers.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

internal sealed class EmulatedNzbJob
{
    public string NzoId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Category { get; init; } = "animekai";
    public string Status { get; set; } = "Queued";
    public string StoragePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; } = 350_000_000;
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
}

/// <summary>
/// SABnzbd-compatible HTTP API emulation for Sonarr v4 and Radarr v5.
/// Fulfills grabbed AnimeKai NZBs as zero-storage .strm + enriched .nfo or remuxed .mkv files.
/// </summary>
public class AnimeDownloadEmulationService
{
    private static readonly object SubscribedShowsLock = new();
    private readonly ConcurrentDictionary<string, EmulatedNzbJob> _jobs = new();
    private readonly IAnimeSyncService _syncService;
    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor? _libraryMonitor;
    private readonly IEnumerable<IAnimeStreamProvider>? _providers;
    private readonly AniListCatalog? _aniListCatalog;
    private readonly TmdbCatalog? _tmdbCatalog;
    private readonly SourceRegistry? _sourceRegistry;
    private readonly ILogger<AnimeDownloadEmulationService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeDownloadEmulationService"/> class.
    /// </summary>
    public AnimeDownloadEmulationService(
        IAnimeSyncService syncService,
        ILibraryManager libraryManager,
        ILogger<AnimeDownloadEmulationService> logger,
        IEnumerable<IAnimeStreamProvider>? providers = null,
        ILibraryMonitor? libraryMonitor = null,
        AniListCatalog? aniListCatalog = null,
        TmdbCatalog? tmdbCatalog = null,
        SourceRegistry? sourceRegistry = null)
    {
        _syncService = syncService;
        _libraryManager = libraryManager;
        _logger = logger;
        _providers = providers;
        _libraryMonitor = libraryMonitor;
        _aniListCatalog = aniListCatalog;
        _tmdbCatalog = tmdbCatalog;
        _sourceRegistry = sourceRegistry;
    }

    /// <summary>
    /// Enqueues a synthetic NZB XML payload sent by Sonarr/Radarr and fulfills it in the background.
    /// </summary>
    public string EnqueueNzb(string nzbXml, string? category, PluginConfiguration config)
    {
        var nzoId = $"SABnzbd_nzo_{Guid.NewGuid():N}".Substring(0, 26);
        var tokenStr = ExtractTokenFromNzb(nzbXml);
        var payload = NewznabIndexerService.DecodeToken(tokenStr);
        var jobName = payload != null
            ? $"{payload.ShowTitle} - S{payload.Season:D2}E{payload.Episode:D2}"
            : "AnimeKai Release";

        var job = new EmulatedNzbJob
        {
            NzoId = nzoId,
            Name = jobName,
            Category = string.IsNullOrWhiteSpace(category) ? "animekai" : category,
            Status = "Downloading"
        };
        _jobs[nzoId] = job;

        _ = Task.Run(() => ProcessJobAsync(job, payload, config.Clone()));
        return nzoId;
    }

    /// <summary>
    /// Returns SABnzbd-compatible queue JSON.
    /// </summary>
    public object GetQueue()
    {
        var slots = _jobs.Values
            .Where(j => j.Status is "Queued" or "Downloading")
            .Select(j => new
            {
                nzo_id = j.NzoId,
                filename = j.Name,
                cat = j.Category,
                status = j.Status,
                percentage = "50",
                mb = "350.00",
                mbleft = "175.00"
            })
            .ToArray();

        return new
        {
            queue = new
            {
                paused = false,
                noofslots = slots.Length,
                slots
            }
        };
    }

    /// <summary>
    /// Returns SABnzbd-compatible history JSON.
    /// </summary>
    public object GetHistory()
    {
        var slots = _jobs.Values
            .Where(j => j.Status is "Completed" or "Failed")
            .OrderByDescending(j => j.CompletedUtc ?? j.CreatedUtc)
            .Take(50)
            .Select(j => new
            {
                nzo_id = j.NzoId,
                name = j.Name,
                nzb_name = $"{j.Name}.nzb",
                category = j.Category,
                status = j.Status,
                storage = j.StoragePath,
                bytes = j.SizeBytes,
                completed = new DateTimeOffset(j.CompletedUtc ?? DateTime.UtcNow).ToUnixTimeSeconds()
            })
            .ToArray();

        return new
        {
            history = new
            {
                noofslots = slots.Length,
                slots
            }
        };
    }

    /// <summary>
    /// Returns SABnzbd-compatible config JSON for Sonarr/Radarr validation.
    /// </summary>
    public object GetSabConfig(PluginConfiguration config)
    {
        var completeDir = !string.IsNullOrWhiteSpace(config.ArrDownloadPath)
            ? config.ArrDownloadPath
            : (!string.IsNullOrWhiteSpace(config.DedicatedStoragePath) ? config.DedicatedStoragePath : "/data/animekai");

        return new
        {
            config = new
            {
                misc = new
                {
                    complete_dir = completeDir,
                    enable_tv_sorting = 0,
                    enable_movie_sorting = 0
                },
                categories = new[]
                {
                    new { name = "animekai", dir = completeDir },
                    new { name = "anime", dir = completeDir },
                    new { name = "tv", dir = string.IsNullOrWhiteSpace(config.TvStoragePath) ? "/data/streams/tv" : config.TvStoragePath },
                    new { name = "movies", dir = string.IsNullOrWhiteSpace(config.MoviesStoragePath) ? "/data/streams/movies" : config.MoviesStoragePath }
                }
            }
        };
    }

    private async Task ProcessJobAsync(EmulatedNzbJob job, NzbPayloadToken? payload, PluginConfiguration config)
    {
        try
        {
            if (payload == null)
            {
                job.Status = "Failed";
                job.CompletedUtc = DateTime.UtcNow;
                return;
            }

            if (string.Equals(payload.Source, "direct-anime", StringComparison.OrdinalIgnoreCase)
                && _aniListCatalog is not null
                && _sourceRegistry is not null
                && int.TryParse(payload.ShowSlug, out var aniListId))
            {
                var animeStorageRoot = !string.IsNullOrWhiteSpace(config.DedicatedStoragePath) ? config.DedicatedStoragePath : "/data/animekai";
                var (targetDir, written) = await DirectArrHelper.FulfillDirectAnimeAsync(
                    aniListId,
                    payload.ShowTitle,
                    payload.Season,
                    payload.Episode > 0 ? payload.Episode : null,
                    animeStorageRoot,
                    _aniListCatalog,
                    _sourceRegistry,
                    config,
                    _logger,
                    CancellationToken.None).ConfigureAwait(false);
                if (written == 0)
                {
                    job.Status = "Failed";
                    job.CompletedUtc = DateTime.UtcNow;
                    return;
                }

                TriggerTargetedScan(targetDir);
                job.StoragePath = targetDir;
                job.Status = "Completed";
                job.CompletedUtc = DateTime.UtcNow;
                return;
            }

            if (string.Equals(payload.Source, "direct-film", StringComparison.OrdinalIgnoreCase))
            {
                var targetDir = await DirectArrHelper.FulfillDirectFilmAsync(payload, _tmdbCatalog, config, CancellationToken.None).ConfigureAwait(false);
                TriggerTargetedScan(targetDir);
                job.StoragePath = targetDir;
                job.Status = "Completed";
                job.CompletedUtc = DateTime.UtcNow;
                return;
            }

            if (string.Equals(payload.Source, "moviestv", StringComparison.OrdinalIgnoreCase))
            {
                var streamUrl = MovieTvStreamProvider.BuildSignedStreamUrl(config, payload.Provider, payload.EpisodeId, payload.ShowSlug);
                var safeTitle = Sanitize(payload.ShowTitle);
                string targetDir;
                string strmFile;
                if (payload.IsMovie)
                {
                    var moviesRoot = string.IsNullOrWhiteSpace(config.MoviesStoragePath) ? "/data/streams/movies" : config.MoviesStoragePath;
                    targetDir = Path.Combine(moviesRoot, safeTitle);
                    Directory.CreateDirectory(targetDir);
                    strmFile = Path.Combine(targetDir, $"{safeTitle}.strm");
                    var nfoPath = Path.Combine(targetDir, $"{safeTitle}.nfo");
                    if (!File.Exists(nfoPath))
                    {
                        var nfo = $"<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <title>{System.Security.SecurityElement.Escape(payload.ShowTitle)}</title>\n</movie>\n";
                        await File.WriteAllTextAsync(nfoPath, nfo, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                else
                {
                    var tvRoot = string.IsNullOrWhiteSpace(config.TvStoragePath) ? "/data/streams/tv" : config.TvStoragePath;
                    var showDir = Path.Combine(tvRoot, safeTitle);
                    targetDir = Path.Combine(showDir, $"Season {payload.Season:D2}");
                    Directory.CreateDirectory(targetDir);
                    strmFile = Path.Combine(targetDir, $"{safeTitle} - S{payload.Season:D2}E{payload.Episode:D2}.strm");
                }

                await File.WriteAllTextAsync(strmFile, streamUrl, CancellationToken.None).ConfigureAwait(false);
                TriggerTargetedScan(targetDir);
                job.StoragePath = targetDir;
                job.Status = "Completed";
                job.CompletedUtc = DateTime.UtcNow;
                return;
            }

            if (string.Equals(config.ArrFulfillmentMode, "MkvImport", StringComparison.OrdinalIgnoreCase))
            {
                var consumetUrl = string.IsNullOrWhiteSpace(config.ConsumetApiUrl) ? "http://consumet-proxy:3000" : config.ConsumetApiUrl;
                var cachedMkv = await MkvRemuxHelper.EnsureConsumetMkvAsync(consumetUrl, payload.Provider, payload.EpisodeId, _logger, CancellationToken.None).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(cachedMkv) || !File.Exists(cachedMkv))
                {
                    job.Status = "Failed";
                    job.CompletedUtc = DateTime.UtcNow;
                    return;
                }

                var baseDir = !string.IsNullOrWhiteSpace(config.ArrDownloadPath)
                    ? config.ArrDownloadPath
                    : "/tmp/animekai-arr-downloads";
                var jobDir = Path.Combine(baseDir, Sanitize(job.Name));
                Directory.CreateDirectory(jobDir);
                var destMkv = Path.Combine(jobDir, $"{Sanitize(job.Name)}.mkv");
                File.Copy(cachedMkv, destMkv, overwrite: true);

                job.StoragePath = jobDir;
                job.SizeBytes = new FileInfo(destMkv).Length;
                job.Status = "Completed";
                job.CompletedUtc = DateTime.UtcNow;
                return;
            }

            // Default "Strm" mode: subscribe show in Consumet and sync directly into /data/animekai/
            lock (SubscribedShowsLock)
            {
                var currentShows = Plugin.Instance?.Configuration.ConsumetSubscribedShows ?? config.ConsumetSubscribedShows ?? string.Empty;
                var existing = currentShows
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();

                if (!existing.Contains(payload.ShowSlug, StringComparer.OrdinalIgnoreCase))
                {
                    existing.Add(payload.ShowSlug);
                    if (Plugin.Instance != null)
                    {
                        Plugin.Instance.Configuration.EnableConsumet = true;
                        Plugin.Instance.Configuration.ConsumetSubscribedShows = string.Join(",", existing);
                        Plugin.Instance.SaveConfiguration();
                    }
                }
            }

            var storageRoot = !string.IsNullOrWhiteSpace(config.DedicatedStoragePath) ? config.DedicatedStoragePath : "/data/animekai";
            var consumetProvider = _providers?.FirstOrDefault(p => string.Equals(p.ProviderId, "consumet", StringComparison.OrdinalIgnoreCase));
            if (consumetProvider != null && !string.IsNullOrWhiteSpace(payload.ShowSlug))
            {
                var singleConfig = config.Clone();
                singleConfig.EnableConsumet = true;
                singleConfig.EnableConsumetTrending = false;
                singleConfig.ConsumetSubscribedShows = payload.ShowSlug;
                await consumetProvider.SyncEpisodesAsync(new SyncContext(singleConfig, storageRoot, config.EnableSymlink), null, CancellationToken.None).ConfigureAwait(false);
                var scanRoot = payload.IsMovie
                    ? AnimeStorageLinker.ResolveMoviesStorageRoot(storageRoot)
                    : AnimeStorageLinker.ResolveTvStorageRoot(storageRoot);
                TriggerTargetedScan(ResolveShowDirectory(scanRoot, payload.ShowTitle, payload.ShowSlug));
            }
            else
            {
                await _syncService.SyncAllAsync("consumet", CancellationToken.None).ConfigureAwait(false);
            }
            var typedRoot = payload.IsMovie
                ? AnimeStorageLinker.ResolveMoviesStorageRoot(storageRoot)
                : AnimeStorageLinker.ResolveTvStorageRoot(storageRoot);
            job.StoragePath = ResolveShowDirectory(typedRoot, payload.ShowTitle, payload.ShowSlug);
            job.Status = "Completed";
            job.CompletedUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AnimeKai *Arr download emulation failed for {Job}", job.Name);
            job.Status = "Failed";
            job.CompletedUtc = DateTime.UtcNow;
        }
    }

    private void TriggerTargetedScan(string targetPath)
    {
        if (_libraryMonitor != null)
        {
            _libraryMonitor.ReportFileSystemChanged(targetPath);
        }
        else
        {
            _ = _libraryManager.ValidateMediaLibrary(new Progress<double>(), CancellationToken.None);
        }
    }

    private static string? ExtractTokenFromNzb(string nzbXml)
    {
        try
        {
            var doc = XDocument.Parse(nzbXml);
            return doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "meta" &&
                    string.Equals(e.Attribute("type")?.Value, "animekai-token", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string ResolveShowDirectory(string root, string showTitle, string? showSlug)
    {
        var direct = Path.Combine(root, Sanitize(showTitle));
        if (Directory.Exists(direct) || !Directory.Exists(root))
        {
            return direct;
        }

        static string Normalize(string value) =>
            new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        var targetTitle = Normalize(showTitle);
        var targetSlug = string.IsNullOrWhiteSpace(showSlug) ? string.Empty : Normalize(showSlug);

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var normDir = Normalize(Path.GetFileName(dir));
            if ((!string.IsNullOrEmpty(targetTitle) && normDir == targetTitle) ||
                (!string.IsNullOrEmpty(targetSlug) && normDir == targetSlug))
            {
                return dir;
            }
        }

        return direct;
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}
