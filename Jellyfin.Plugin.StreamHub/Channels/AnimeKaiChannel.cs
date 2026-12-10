using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.CloudStream;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Channels;

/// <summary>
/// Native Jellyfin Channel providing CloudStream-style live browsing, search, and playback
/// across configured English Anime, Movie, and TV providers. Opt-in via EnableCloudStreamChannel.
/// </summary>
public class AnimeKaiChannel : IChannel, ISupportsLatestMedia, IRequiresMediaInfoCallback, IHasCacheKey
{
    private readonly CloudStreamGatewayClient _gateway;
    private readonly ILogger<AnimeKaiChannel> _logger;

    public AnimeKaiChannel(CloudStreamGatewayClient gateway, ILogger<AnimeKaiChannel> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public string Name => "StreamHub & CloudStream";
    public string Description => "Universal on-demand AnimeKai, Live-Action Movies & TV streaming channel powered by CloudStream-style providers and hoster extractors.";
    public string DataVersion => "1.0.0";
    public string HomePageUrl => "https://github.com/FaserF/jellyfin-streamhub";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = new List<ChannelMediaContentType>
        {
            ChannelMediaContentType.Episode,
            ChannelMediaContentType.Movie
        },
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video },
        SupportsContentDownloading = Config.EnableOnDemandDownload,
        SupportsSortOrderToggle = false,
        MaxPageSize = 50
    };

    public bool IsEnabledFor(string userId) => Config.EnableCloudStreamChannel;

    public string GetCacheKey(string? userId)
        => $"{DataVersion}_{Config.EnableCloudStreamChannel}_{Config.CloudStreamEnabledProviders}_{DateTime.UtcNow:yyyyMMddHH}";

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        if (!Config.EnableCloudStreamChannel)
        {
            return new ChannelItemResult();
        }

        if (string.IsNullOrWhiteSpace(query.FolderId))
        {
            return new ChannelItemResult
            {
                Items = new List<ChannelItemInfo>
                {
                    CreateCategory("cat_trending_anime", "Trending Anime", "Currently trending anime series"),
                    CreateCategory("cat_airing_anime", "Top Airing Anime", "Latest airing anime episodes"),
                    CreateCategory("cat_popular_anime", "Popular Anime", "All-time popular anime"),
                    CreateCategory("cat_trending_movies", "Trending Movies", "Trending English movies"),
                    CreateCategory("cat_trending_tv", "Trending TV Shows", "Trending English TV series")
                },
                TotalRecordCount = 5
            };
        }

        var page = query.StartIndex.HasValue && query.Limit.HasValue && query.Limit.Value > 0
            ? (query.StartIndex.Value / query.Limit.Value) + 1
            : 1;

        if (query.FolderId.StartsWith("cat_", StringComparison.Ordinal))
        {
            var (type, category) = query.FolderId switch
            {
                "cat_trending_anime" => ("anime", "trending"),
                "cat_airing_anime" => ("anime", "airing"),
                "cat_popular_anime" => ("anime", "popular"),
                "cat_trending_movies" => ("movie", "trending"),
                "cat_trending_tv" => ("tv", "recent"),
                _ => ("all", "trending")
            };
            var feed = await _gateway.GetFeedsAsync(type, category, page, cancellationToken).ConfigureAwait(false);
            var items = feed.Select(MapMediaToFolderItem).ToList();
            return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
        }

        if (query.FolderId.StartsWith("show|", StringComparison.Ordinal))
        {
            var parts = query.FolderId.Split('|', 3);
            if (parts.Length == 3)
            {
                var info = await _gateway.GetMediaInfoAsync(parts[1], parts[2], cancellationToken).ConfigureAwait(false);
                if (info != null)
                {
                    var eps = info.Episodes.Select(ep => new ChannelItemInfo
                    {
                        Id = $"ep|{parts[1]}|{parts[2]}|{ep.Id}",
                        Name = $"{ep.Number}. {ep.Title}",
                        Type = ChannelItemType.Media,
                        ContentType = info.Type.Equals("Movie", StringComparison.OrdinalIgnoreCase)
                            ? ChannelMediaContentType.Movie
                            : ChannelMediaContentType.Episode,
                        MediaType = ChannelMediaType.Video,
                        IndexNumber = ep.Number,
                        ParentIndexNumber = ep.Season,
                        Overview = info.Description,
                        ImageUrl = info.Image,
                        SeriesName = info.Title
                    }).ToList();
                    return new ChannelItemResult { Items = eps, TotalRecordCount = eps.Count };
                }
            }
        }

        return new ChannelItemResult();
    }

    public async Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
    {
        if (!Config.EnableCloudStreamChannel)
        {
            return Array.Empty<ChannelItemInfo>();
        }

        var feed = await _gateway.GetFeedsAsync("anime", "airing", 1, cancellationToken).ConfigureAwait(false);
        return feed.Select(MapMediaToFolderItem).ToList();
    }

    public async Task<IEnumerable<ChannelItemInfo>> SearchAsync(string searchTerm, CancellationToken cancellationToken)
    {
        if (!Config.EnableCloudStreamChannel || string.IsNullOrWhiteSpace(searchTerm))
        {
            return Array.Empty<ChannelItemInfo>();
        }
        var results = await _gateway.SearchAsync(searchTerm, "all", cancellationToken).ConfigureAwait(false);
        return results.Select(MapMediaToFolderItem).ToList();
    }

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    public IEnumerable<ImageType> GetSupportedChannelImages()
        => new[] { ImageType.Primary, ImageType.Thumb, ImageType.Backdrop };

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        if (!Config.EnableCloudStreamChannel || !id.StartsWith("ep|", StringComparison.Ordinal))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var parts = id.Split('|', 4);
        if (parts.Length < 4) return Array.Empty<MediaSourceInfo>();

        var watch = await _gateway.WatchEpisodeAsync(parts[1], parts[3], parts[2], cancellationToken).ConfigureAwait(false);
        if (watch == null || watch.Sources.Count == 0)
        {
            _logger.LogWarning("No playable sources returned for {ChannelItemId}", id);
            return Array.Empty<MediaSourceInfo>();
        }

        var sources = new List<MediaSourceInfo>();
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

            sources.Add(new MediaSourceInfo
            {
                Id = $"{id}|{src.Extractor}|{src.Quality}",
                Name = $"{watch.Provider} ({src.Extractor} - {src.Quality})",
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

        return sources;
    }

    private static ChannelItemInfo CreateCategory(string id, string name, string overview) => new()
    {
        Id = id,
        Name = name,
        Overview = overview,
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container
    };

    private static ChannelItemInfo MapMediaToFolderItem(CloudStreamMediaItem item) => new()
    {
        Id = $"show|{item.Provider}|{item.Id}",
        Name = $"{item.Title} [{item.Provider}]",
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container,
        ImageUrl = item.Image,
        ProductionYear = int.TryParse(item.ReleaseDate, out var y) ? y : null
    };
}
