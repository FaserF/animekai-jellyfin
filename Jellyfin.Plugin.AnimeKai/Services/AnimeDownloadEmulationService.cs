using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Jellyfin.Plugin.AnimeKai.Providers.Consumet;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services;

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
    private readonly ConcurrentDictionary<string, EmulatedNzbJob> _jobs = new();
    private readonly IAnimeSyncService _syncService;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<AnimeDownloadEmulationService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeDownloadEmulationService"/> class.
    /// </summary>
    public AnimeDownloadEmulationService(
        IAnimeSyncService syncService,
        ILibraryManager libraryManager,
        ILogger<AnimeDownloadEmulationService> logger)
    {
        _syncService = syncService;
        _libraryManager = libraryManager;
        _logger = logger;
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
                    new { name = "tv", dir = completeDir },
                    new { name = "movies", dir = completeDir }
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
            var existing = (config.ConsumetSubscribedShows ?? string.Empty)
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

            await _syncService.SyncAllAsync("consumet", CancellationToken.None).ConfigureAwait(false);
            var storageRoot = !string.IsNullOrWhiteSpace(config.DedicatedStoragePath) ? config.DedicatedStoragePath : "/data/animekai";
            var typedRoot = payload.IsMovie
                ? AnimeStorageLinker.ResolveMoviesStorageRoot(storageRoot)
                : AnimeStorageLinker.ResolveTvStorageRoot(storageRoot);
            job.StoragePath = Path.Combine(typedRoot, Sanitize(payload.ShowTitle));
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

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}
