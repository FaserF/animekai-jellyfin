using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.CloudStream;

/// <summary>
/// Optional IAnimeStreamProvider that queries CloudStream-style /cs/* fallback sources and hoster extractors
/// when EnableExtractorFallback is enabled.
/// </summary>
public class CloudStreamFallbackProvider : IAnimeStreamProvider
{
    private readonly CloudStreamGatewayClient _gateway;
    private readonly ILogger<CloudStreamFallbackProvider> _logger;

    public CloudStreamFallbackProvider(CloudStreamGatewayClient gateway, ILogger<CloudStreamFallbackProvider> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public string ProviderId => "cloudstream";
    public string DisplayName => "CloudStream Hoster Fallback";

    public bool IsEnabled(PluginConfiguration config) => config.EnableExtractorFallback;

    public Task<ProviderSyncResult> SyncEpisodesAsync(SyncContext context, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(100);
        return Task.FromResult(new ProviderSyncResult(ProviderId, DisplayName, true, 0, "On-demand fallback provider"));
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        var title = item is Episode ep ? ep.SeriesName : item.Name;
        if (string.IsNullOrWhiteSpace(title)) return Array.Empty<MediaSourceInfo>();

        var type = item is Movie ? "movie" : "anime";
        var matches = await _gateway.SearchAsync(title, type, cancellationToken).ConfigureAwait(false);
        var best = matches.FirstOrDefault();
        if (best == null) return Array.Empty<MediaSourceInfo>();

        var info = await _gateway.GetMediaInfoAsync(best.Provider, best.Id, cancellationToken).ConfigureAwait(false);
        if (info == null || info.Episodes.Count == 0) return Array.Empty<MediaSourceInfo>();

        var targetEpNum = item is Episode episode ? (episode.IndexNumber ?? 1) : 1;
        var targetEp = info.Episodes.FirstOrDefault(e => e.Number == targetEpNum) ?? info.Episodes.First();

        var watch = await _gateway.WatchEpisodeAsync(best.Provider, targetEp.Id, best.Id, cancellationToken).ConfigureAwait(false);
        if (watch == null || watch.Sources.Count == 0) return Array.Empty<MediaSourceInfo>();

        var results = new List<MediaSourceInfo>();
        foreach (var src in watch.Sources)
        {
            var streams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video, Index = 0, IsDefault = true },
                new() { Type = MediaStreamType.Audio, Index = 1, Language = "eng", IsDefault = true }
            };
            var subIdx = 2;
            foreach (var sub in watch.Subtitles)
            {
                streams.Add(new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Index = subIdx++,
                    Language = sub.Lang,
                    Title = sub.Lang,
                    Codec = "vtt",
                    IsExternal = true,
                    DeliveryMethod = SubtitleDeliveryMethod.External,
                    Path = sub.Url,
                    DeliveryUrl = sub.Url
                });
            }

            results.Add(new MediaSourceInfo
            {
                Id = $"cs_{best.Provider}_{targetEp.Id}_{src.Extractor}_{src.Quality}",
                Name = $"[CloudStream Fallback] {best.Provider} ({src.Extractor} - {src.Quality})",
                Path = src.Url,
                Protocol = MediaProtocol.Http,
                Container = src.IsM3U8 ? "hls" : "mp4",
                IsRemote = true,
                SupportsDirectPlay = true,
                SupportsDirectStream = true,
                SupportsTranscoding = true,
                RequiredHttpHeaders = watch.Headers,
                MediaStreams = streams
            });
        }

        _logger.LogDebug("CloudStream fallback exposed {Count} sources for {Title}", results.Count, title);
        return results;
    }
}
