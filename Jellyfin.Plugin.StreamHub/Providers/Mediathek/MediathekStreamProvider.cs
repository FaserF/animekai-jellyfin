using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Downloading.Models;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Integration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Library;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Subscriptions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediathekView.Api.External;
using MediathekView.Api.Models;
using MediathekView.Api.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek;

/// <summary>
/// StreamHub provider adapter for public-service Mediathek content (ARD, ZDF, ORF, SRF, KiKA, ARTE, 3sat).
/// Supports smart subscription provisioning (.strm or full downloads) and Top Streams / Trending sync.
/// </summary>
public class MediathekStreamProvider : IAnimeStreamProvider
{
    private readonly ILogger<MediathekStreamProvider> _logger;
    private readonly ISubscriptionProcessor _subscriptionProcessor;
    private readonly IMediathekViewApiClient _apiClient;
    private readonly IConfigurationProvider _configurationProvider;
    private readonly IMissingEpisodeService? _missingEpisodeService;
    private readonly ISeerrNotificationService? _seerrNotification;
    private readonly IVirtualLibrarySyncService? _virtualLibrarySyncService;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediathekStreamProvider"/> class.
    /// </summary>
    public MediathekStreamProvider(
        ILogger<MediathekStreamProvider> logger,
        ISubscriptionProcessor subscriptionProcessor,
        IMediathekViewApiClient apiClient,
        IConfigurationProvider configurationProvider,
        IMissingEpisodeService? missingEpisodeService = null,
        ISeerrNotificationService? seerrNotification = null,
        IVirtualLibrarySyncService? virtualLibrarySyncService = null)
    {
        _logger = logger;
        _subscriptionProcessor = subscriptionProcessor;
        _apiClient = apiClient;
        _configurationProvider = configurationProvider;
        _missingEpisodeService = missingEpisodeService;
        _seerrNotification = seerrNotification;
        _virtualLibrarySyncService = virtualLibrarySyncService;
    }

    /// <inheritdoc />
    public string ProviderId => "mediathek";

    /// <inheritdoc />
    public string DisplayName => "Mediathek (ARD / ZDF / ORF / SRF / KiKA / ARTE / 3sat)";

    /// <inheritdoc />
    public ProviderCategory Category => ProviderCategory.Mediathek;

    /// <inheritdoc />
    public bool IsEnabled(Jellyfin.Plugin.StreamHub.Configuration.PluginConfiguration config) => config.Mediathek.EnableMediathek;

    /// <inheritdoc />
    public async Task<ProviderSyncResult> SyncEpisodesAsync(
        SyncContext context,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var mediathekConfig = context.Configuration.Mediathek;
        if (!mediathekConfig.EnableMediathek)
        {
            return new ProviderSyncResult(ProviderId, DisplayName, true, 0, "Disabled");
        }

        int totalQueued = 0;
        var enabledSubs = mediathekConfig.Subscriptions.Where(s => s.IsEnabled).ToList();
        bool preferStream = string.Equals(mediathekConfig.MediathekSyncMode, "Stream", StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < enabledSubs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sub = enabledSubs[i];
            if (preferStream && !sub.Download.UseStreamingUrlFiles)
            {
                sub.Download = sub.Download with { UseStreamingUrlFiles = true };
            }

            try
            {
                int count = await _subscriptionProcessor.ProcessSubscriptionAsync(sub, cancellationToken).ConfigureAwait(false);
                totalQueued += count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to process Mediathek subscription '{Name}'", sub.Name);
            }

            progress?.Report((double)(i + 1) / Math.Max(1, enabledSubs.Count) * 80.0);
        }

        if (mediathekConfig.EnableMediathekTrending)
        {
            totalQueued += await SyncTrendingStreamsAsync(mediathekConfig, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            CleanupTrendingStreams(mediathekConfig, cancellationToken);
        }

        if (!mediathekConfig.VirtualLibrary.EnableVirtualLibrary && _virtualLibrarySyncService != null)
        {
            await _virtualLibrarySyncService.SyncVirtualLibraryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_missingEpisodeService != null && mediathekConfig.MissingEpisodes.EnableMissingEpisodesSync)
        {
            totalQueued += await _missingEpisodeService.SyncMissingEpisodesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_seerrNotification != null && mediathekConfig.EnableMediathekSeerrBridge && totalQueued > 0)
        {
            await _seerrNotification.TriggerRecentlyAddedScanAsync(cancellationToken).ConfigureAwait(false);
        }

        progress?.Report(100.0);
        return new ProviderSyncResult(
            ProviderId,
            DisplayName,
            true,
            totalQueued,
            $"Processed {enabledSubs.Count} subscription(s), queued/synced {totalQueued} Mediathek item(s).");
    }

    /// <inheritdoc />
    public Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        // Handled by MediathekMediaSourceProvider (registered directly as IMediaSourceProvider).
        return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
    }

    private async Task<int> SyncTrendingStreamsAsync(
        Configuration.PluginConfiguration mediathekConfig,
        CancellationToken cancellationToken)
    {
        var rootPath = !string.IsNullOrWhiteSpace(mediathekConfig.Paths.DefaultSubscriptionShowPath)
            ? mediathekConfig.Paths.DefaultSubscriptionShowPath
            : "/data/mediathek/tv";

        var trendingDir = Path.Combine(rootPath, "Mediathek Top Streams");
        Directory.CreateDirectory(trendingDir);

        var channels = (mediathekConfig.MediathekTrendingChannels ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        var query = new ApiQueryDto
        {
            Queries = channels.Length > 0
                ? new System.Collections.ObjectModel.Collection<QueryFieldsDto> { new() { Fields = new System.Collections.ObjectModel.Collection<QueryFieldType> { QueryFieldType.Channel }, Query = string.Join(" ", channels) } }
                : new System.Collections.ObjectModel.Collection<QueryFieldsDto>(),
            SortBy = SortBy.Timestamp,
            SortOrder = SortOrder.Desc,
            Future = false,
            Size = Math.Clamp(mediathekConfig.MediathekTrendingLimit, 1, 50),
            Offset = 0
        };

        try
        {
            var result = await _apiClient.SearchAsync(query, cancellationToken).ConfigureAwait(false);
            var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int synced = 0;
            foreach (var item in result.Results)
            {
                var streamUrl = item.VideoUrls?.OrderByDescending(v => (int)v.Quality).FirstOrDefault()?.Url;
                if (string.IsNullOrWhiteSpace(streamUrl))
                {
                    continue;
                }

                var safeName = SanitizeFileName($"{item.Channel} - {item.Topic} - {item.Title}");
                var strmPath = Path.Combine(trendingDir, $"{safeName}.strm");
                keepPaths.Add(strmPath);
                if (!File.Exists(strmPath))
                {
                    await File.WriteAllTextAsync(strmPath, streamUrl + Environment.NewLine, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    synced++;
                }
            }

            if (result.Results.Count > 0)
            {
                VirtualLibraryCleaner.PruneStaleGeneratedFiles(trendingDir, keepPaths, _logger, cancellationToken);
            }

            return synced;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to sync Mediathek Top Streams");
            return 0;
        }
    }

    /// <inheritdoc />
    public async Task CleanupDisabledAsync(SyncContext context, CancellationToken cancellationToken)
    {
        CleanupTrendingStreams(context.Configuration.Mediathek, cancellationToken);
        if (_virtualLibrarySyncService != null)
        {
            await _virtualLibrarySyncService.SyncVirtualLibraryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void CleanupTrendingStreams(Configuration.PluginConfiguration mediathekConfig, CancellationToken cancellationToken)
    {
        var rootPath = !string.IsNullOrWhiteSpace(mediathekConfig.Paths.DefaultSubscriptionShowPath)
            ? mediathekConfig.Paths.DefaultSubscriptionShowPath
            : "/data/mediathek/tv";

        var trendingDir = Path.Combine(rootPath, "Mediathek Top Streams");
        VirtualLibraryCleaner.PruneStaleGeneratedFiles(trendingDir, new HashSet<string>(StringComparer.OrdinalIgnoreCase), _logger, cancellationToken);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }

        return sb.ToString().Trim();
    }
}
