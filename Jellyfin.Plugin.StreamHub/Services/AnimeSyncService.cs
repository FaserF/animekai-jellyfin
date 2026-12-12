using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Orchestrates synchronization across all registered anime fan-edits and streaming providers.
/// </summary>
public class AnimeSyncService : IAnimeSyncService
{
    private readonly IEnumerable<IAnimeStreamProvider> _providers;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSegmentManager? _mediaSegmentManager;
    private readonly IEnumerable<IMediaSegmentProvider>? _segmentProviders;
    private readonly IMediaSourceManager? _mediaSourceManager;
    private readonly ILogger<AnimeSyncService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeSyncService"/> class.
    /// </summary>
    public AnimeSyncService(
        IEnumerable<IAnimeStreamProvider> providers,
        ILibraryManager libraryManager,
        ILogger<AnimeSyncService> logger,
        IMediaSegmentManager? mediaSegmentManager = null,
        IEnumerable<IMediaSegmentProvider>? segmentProviders = null,
        IMediaSourceManager? mediaSourceManager = null)
    {
        _providers = providers;
        _libraryManager = libraryManager;
        _logger = logger;
        _mediaSegmentManager = mediaSegmentManager;
        _segmentProviders = segmentProviders;
        _mediaSourceManager = mediaSourceManager;
    }

    /// <inheritdoc />
    public async Task<OverallSyncResult> SyncAllAsync(
        string? specificProviderId = null,
        CancellationToken cancellationToken = default,
        IProgress<double>? progress = null)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var storageRoot = ResolveDedicatedStorageRoot();
        var context = new SyncContext(config, storageRoot, config.EnableSymlink);

        var activeProviders = _providers.Where(p =>
            string.IsNullOrWhiteSpace(specificProviderId)
                ? p.IsEnabled(config)
                : string.Equals(p.ProviderId, specificProviderId, StringComparison.OrdinalIgnoreCase)).ToList();

        if (string.IsNullOrWhiteSpace(specificProviderId))
        {
            foreach (var disabledProvider in _providers.Where(p => !p.IsEnabled(config)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await disabledProvider.CleanupDisabledAsync(context, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Cleanup failed for disabled provider {Id}", disabledProvider.ProviderId);
                }
            }
        }

        if (activeProviders.Count == 0)
        {
            _logger.LogInformation("No anime stream providers currently enabled for synchronization.");
            return new OverallSyncResult(true, 0, new List<ProviderSyncResult>(), "No providers currently enabled.");
        }

        var tvRoots = (_libraryManager.GetVirtualFolders() ?? new List<MediaBrowser.Model.Entities.VirtualFolderInfo>())
            .Where(v => string.Equals(v.CollectionType?.ToString(), "tvshows", StringComparison.OrdinalIgnoreCase))
            .SelectMany(v => v.Locations ?? Array.Empty<string>())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!tvRoots.Contains("/data/tv", StringComparer.OrdinalIgnoreCase) && Directory.Exists("/data/tv"))
        {
            tvRoots.Add("/data/tv");
        }

        AnimeStorageMigration.MigrateLegacyFlatLayout(storageRoot, _logger, tvRoots);

        if (config.AutoRegisterLibraryPath)
        {
            AnimeStorageLinker.EnsureStoragePathInLibrary(_libraryManager, storageRoot, _logger);
        }

        if (config.Mediathek.EnableMediathek && config.Mediathek.AutoRegisterMediathekLibraryPath)
        {
            var medTv = string.IsNullOrWhiteSpace(config.Mediathek.Paths.DefaultSubscriptionShowPath)
                ? "/data/mediathek/tv"
                : config.Mediathek.Paths.DefaultSubscriptionShowPath;
            AnimeStorageLinker.EnsureStoragePathInLibrary(_libraryManager, medTv, _logger);
        }

        AnimeStorageLinker.CleanupLegacyTargetSymlinks(_libraryManager, storageRoot, _logger);

        var results = new List<ProviderSyncResult>();
        var totalEpisodes = 0;
        var hasFailures = false;

        for (var i = 0; i < activeProviders.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var provider = activeProviders[i];
            try
            {
                _logger.LogInformation("Executing sync for provider: {Name} ({Id})...", provider.DisplayName, provider.ProviderId);
                var providerIndex = i;
                var providerCount = activeProviders.Count;
                IProgress<double>? providerProgress = progress != null
                    ? new Progress<double>(p => progress.Report((providerIndex + Math.Clamp(p, 0.0, 100.0) / 100.0) / providerCount * 100.0))
                    : null;
                var res = await provider.SyncEpisodesAsync(context, providerProgress, cancellationToken).ConfigureAwait(false);
                results.Add(res);
                if (res.Success)
                {
                    totalEpisodes += res.EpisodesSynced;
                }
                else
                {
                    hasFailures = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Synchronization failed for provider {Name}", provider.DisplayName);
                hasFailures = true;
                results.Add(new ProviderSyncResult(provider.ProviderId, provider.DisplayName, false, 0, ex.Message));
            }

            progress?.Report((double)(i + 1) / activeProviders.Count * 100.0);
        }

        // Update plugin state
        if (Plugin.Instance != null)
        {
            config.LastSyncUtc = DateTime.UtcNow;
            config.TotalSyncedEpisodes = totalEpisodes;
            config.LastSyncStatus = hasFailures
                ? $"Sync finished with partial errors. {totalEpisodes} episodes synced across {activeProviders.Count} providers."
                : $"Successfully synchronized {totalEpisodes} episodes across {activeProviders.Count} providers.";
            Plugin.Instance.SaveConfiguration();
        }

        await AnimeInlineSpecialsLinker.SyncAllInlineSpecialsAndMoviesAsync(storageRoot, tvRoots, _logger, cancellationToken, _libraryManager).ConfigureAwait(false);
        await AnimeKaiNfoReader.SyncNfoMetadataToLibraryAsync(_libraryManager, storageRoot, _logger, cancellationToken).ConfigureAwait(false);

        if (_mediaSourceManager != null)
        {
            var unprobedMovies = _libraryManager.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie },
                IsVirtualItem = false
            }).OfType<Movie>()
              .Where(m => AnimeKaiNfoReader.IsAnimeKaiPath(m.Path) &&
                          m.GetMediaStreams().All(s => s.Type != MediaBrowser.Model.Entities.MediaStreamType.Video))
              .ToList();

            foreach (var movie in unprobedMovies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await _mediaSourceManager.GetPlaybackMediaSources(movie, null, true, false, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not auto-probe AnimeKai movie {Movie}", movie.Name);
                }
            }
        }

        if (_mediaSegmentManager != null)
        {
            var animeEpisodes = _libraryManager.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                IsVirtualItem = false
            }).OfType<Episode>().Where(e => AnimeKaiNfoReader.IsAnimeKaiPath(e.Path)).ToList();

            var animeSegProvider = _segmentProviders?.OfType<AnimeMediaSegmentProvider>().FirstOrDefault();
            using var gate = new SemaphoreSlim(4, 4);
            var segTasks = animeEpisodes.Select(async ep =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (animeSegProvider != null)
                    {
                        var libOpts = _libraryManager.GetLibraryOptions(ep);
                        var existingSegs = await _mediaSegmentManager.GetSegmentsAsync(ep, null, libOpts, false).ConfigureAwait(false);
                        if (existingSegs.Any())
                        {
                            return;
                        }

                        var segs = await animeSegProvider.GetMediaSegments(
                            new MediaSegmentGenerationRequest
                            {
                                ItemId = ep.Id,
                                ExistingSegments = Array.Empty<MediaBrowser.Model.MediaSegments.MediaSegmentDto>()
                            },
                            cancellationToken).ConfigureAwait(false);
                        if (segs.Count > 0)
                        {
                            var supported = _mediaSegmentManager.GetSupportedProviders(ep).ToList();
                            var match = supported.FirstOrDefault(p =>
                                string.Equals(p.Item1, animeSegProvider.Name, StringComparison.OrdinalIgnoreCase));
                            var providerId = !string.IsNullOrWhiteSpace(match.Item2)
                                ? match.Item2
                                : supported.FirstOrDefault(p =>
                                    string.Equals(p.Item2, animeSegProvider.Name, StringComparison.OrdinalIgnoreCase)).Item1;
                            if (!string.IsNullOrWhiteSpace(providerId))
                            {
                                await _mediaSegmentManager.DeleteSegmentsAsync(ep.Id, cancellationToken).ConfigureAwait(false);
                                foreach (var seg in segs)
                                {
                                    if (seg.Id == Guid.Empty)
                                    {
                                        seg.Id = Guid.NewGuid();
                                    }

                                    await _mediaSegmentManager.CreateSegmentAsync(seg, providerId).ConfigureAwait(false);
                                }
                            }
                        }
                    }
                    else
                    {
                        var libOpts = _libraryManager.GetLibraryOptions(ep);
                        await _mediaSegmentManager.RunSegmentPluginProviders(ep, libOpts, false, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Segment sync failed for {Ep}", ep.Name);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(segTasks).ConfigureAwait(false);
        }

        if (totalEpisodes > 0)
        {
            _logger.LogInformation("Triggering Jellyfin media library scan for synced anime...");
            _libraryManager.QueueLibraryScan();
        }

        return new OverallSyncResult(!hasFailures, totalEpisodes, results, config.LastSyncStatus);
    }

    /// <inheritdoc />
    public string ResolveDedicatedStorageRoot()
    {
        var config = Plugin.Instance?.Configuration;
        if (!string.IsNullOrWhiteSpace(config?.DedicatedStoragePath))
        {
            try
            {
                Directory.CreateDirectory(config.DedicatedStoragePath);
                return config.DedicatedStoragePath;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Configured DedicatedStoragePath {Path} could not be created; falling back.", config.DedicatedStoragePath);
            }
        }

        // Fast local NVMe path e.g. /data/animekai
        var candidateRoots = new[]
        {
            "/data/animekai",
            "/data/rezero",
            "/opt/docker/data/animekai",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnimeKaiStorage")
        };

        foreach (var candidate in candidateRoots)
        {
            try
            {
                var parent = Path.GetDirectoryName(candidate);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    Directory.CreateDirectory(candidate);
                    return candidate;
                }
            }
            catch
            {
                // Try next
            }
        }

        var fallback = Path.Combine(Path.GetTempPath(), "AnimeKaiStorage");
        Directory.CreateDirectory(fallback);
        return fallback;
    }
}
