using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Providers.CloudStream;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.StreamHub.Virtual;

public enum AnimeVirtualKind
{
    Series,
    Movie,
    Season,
    Episode
}

public sealed record AnimeVirtualEntry(
    Guid VirtualId,
    AnimeVirtualKind Kind,
    string Provider,
    string ExternalId,
    string? ParentShowId,
    string? SeriesTitle,
    int? SeasonNumber,
    int? EpisodeNumber,
    string Title,
    string? Overview,
    string? ImageUrl,
    int? ProductionYear,
    string[] Genres,
    CloudStreamMediaInfo? Info,
    DateTime CachedAtUtc);

/// <summary>
/// Thread-safe deterministic GUID &amp; metadata cache for virtual AnimeKai / CloudStream items
/// (Consumet Anime, Movies &amp; TV) without creating bulk .strm files on disk.
/// Static Fan-Edits (Re:Zero, One Pace, Naruto Kai, Bleach Kai) remain untouched.
/// </summary>
public sealed class AnimeVirtualStore
{
    private static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SearchCacheTtl = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, AnimeVirtualEntry> _entries = new();
    private readonly ConcurrentDictionary<string, (List<CloudStreamMediaItem> Items, DateTime CachedAt)> _searchCache = new(StringComparer.OrdinalIgnoreCase);

    public static Guid CreateVirtualGuid(AnimeVirtualKind kind, string provider, string externalId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes($"ak:{kind}:{provider}:{externalId}"));
        return new Guid(hash);
    }

    public AnimeVirtualEntry RegisterMediaItem(CloudStreamMediaItem item)
    {
        var isMovie = string.Equals(item.Type, "Movie", StringComparison.OrdinalIgnoreCase);
        var kind = isMovie ? AnimeVirtualKind.Movie : AnimeVirtualKind.Series;
        var id = CreateVirtualGuid(kind, item.Provider, item.Id);
        var year = int.TryParse(item.ReleaseDate, out var y) ? y : (int?)null;

        var entry = new AnimeVirtualEntry(
            id,
            kind,
            item.Provider,
            item.Id,
            null,
            item.Title,
            null,
            null,
            item.Title,
            null,
            item.Image,
            year,
            Array.Empty<string>(),
            null,
            DateTime.UtcNow);
        _entries[id] = entry;
        EvictIfNeeded();
        return entry;
    }

    public AnimeVirtualEntry RegisterMediaInfo(CloudStreamMediaInfo info, string provider, string externalId)
    {
        var isMovie = string.Equals(info.Type, "Movie", StringComparison.OrdinalIgnoreCase);
        var kind = isMovie ? AnimeVirtualKind.Movie : AnimeVirtualKind.Series;
        var id = CreateVirtualGuid(kind, provider, externalId);
        var entry = new AnimeVirtualEntry(
            id,
            kind,
            provider,
            externalId,
            null,
            info.Title,
            null,
            null,
            info.Title,
            info.Description,
            info.Image,
            null,
            info.Genres?.ToArray() ?? Array.Empty<string>(),
            info,
            DateTime.UtcNow);
        _entries[id] = entry;
        EvictIfNeeded();
        return entry;
    }

    public AnimeVirtualEntry RegisterSeason(string provider, string showId, string showTitle, int seasonNumber, string? imageUrl)
    {
        var extId = $"{showId}:S{seasonNumber}";
        var id = CreateVirtualGuid(AnimeVirtualKind.Season, provider, extId);
        var entry = new AnimeVirtualEntry(
            id,
            AnimeVirtualKind.Season,
            provider,
            extId,
            showId,
            showTitle,
            seasonNumber,
            null,
            seasonNumber == 0 ? "Specials" : $"Season {seasonNumber}",
            null,
            imageUrl,
            null,
            Array.Empty<string>(),
            null,
            DateTime.UtcNow);
        _entries[id] = entry;
        return entry;
    }

    public AnimeVirtualEntry RegisterEpisode(string provider, string showId, string showTitle, CloudStreamEpisode ep, string? imageUrl, string? overview)
    {
        var id = CreateVirtualGuid(AnimeVirtualKind.Episode, provider, ep.Id);
        var entry = new AnimeVirtualEntry(
            id,
            AnimeVirtualKind.Episode,
            provider,
            ep.Id,
            showId,
            showTitle,
            ep.Season,
            ep.Number,
            string.IsNullOrWhiteSpace(ep.Title) ? $"Episode {ep.Number}" : ep.Title,
            overview,
            imageUrl,
            null,
            Array.Empty<string>(),
            null,
            DateTime.UtcNow);
        _entries[id] = entry;
        return entry;
    }

    public bool TryGet(Guid id, out AnimeVirtualEntry entry)
    {
        if (_entries.TryGetValue(id, out var found))
        {
            if (DateTime.UtcNow - found.CachedAtUtc < EntryTtl)
            {
                entry = found;
                return true;
            }

            _entries.TryRemove(id, out _);
        }

        entry = default!;
        return false;
    }

    public bool TryGetSearchCache(string query, out List<CloudStreamMediaItem> items)
    {
        if (_searchCache.TryGetValue(query, out var cached) && DateTime.UtcNow - cached.CachedAt < SearchCacheTtl)
        {
            items = cached.Items;
            return true;
        }

        items = new List<CloudStreamMediaItem>();
        return false;
    }

    public void SetSearchCache(string query, List<CloudStreamMediaItem> items)
    {
        _searchCache[query] = (items, DateTime.UtcNow);
        if (_searchCache.Count > 256)
        {
            var cutoff = DateTime.UtcNow - SearchCacheTtl;
            foreach (var kv in _searchCache)
            {
                if (kv.Value.CachedAt < cutoff)
                {
                    _searchCache.TryRemove(kv.Key, out _);
                }
            }
        }
    }

    public static BaseItemDto ToBaseItemDto(AnimeVirtualEntry entry)
    {
        var kind = entry.Kind switch
        {
            AnimeVirtualKind.Series => BaseItemKind.Series,
            AnimeVirtualKind.Season => BaseItemKind.Season,
            AnimeVirtualKind.Episode => BaseItemKind.Episode,
            _ => BaseItemKind.Movie
        };

        var seriesGuid = !string.IsNullOrWhiteSpace(entry.ParentShowId)
            ? CreateVirtualGuid(AnimeVirtualKind.Series, entry.Provider, entry.ParentShowId)
            : (Guid?)null;
        var seasonGuid = entry.Kind == AnimeVirtualKind.Episode && !string.IsNullOrWhiteSpace(entry.ParentShowId) && entry.SeasonNumber.HasValue
            ? CreateVirtualGuid(AnimeVirtualKind.Season, entry.Provider, $"{entry.ParentShowId}:S{entry.SeasonNumber.Value}")
            : (Guid?)null;

        return new BaseItemDto
        {
            Id = entry.VirtualId,
            Name = entry.Title,
            Overview = entry.Overview,
            Type = kind,
            MediaType = kind is BaseItemKind.Movie or BaseItemKind.Episode ? MediaType.Video : MediaType.Unknown,
            IsFolder = kind is BaseItemKind.Series or BaseItemKind.Season,
            ProductionYear = entry.ProductionYear,
            Genres = entry.Genres,
            SeriesId = seriesGuid,
            SeriesName = entry.SeriesTitle,
            SeasonId = seasonGuid,
            ParentIndexNumber = entry.SeasonNumber,
            IndexNumber = entry.EpisodeNumber,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["AnimeKaiProvider"] = entry.Provider,
                ["AnimeKaiId"] = entry.ExternalId
            },
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "ak-v1" },
            CanDownload = false,
            CanDelete = false
        };
    }

    public static List<MediaSourceInfo> BuildMediaSources(CloudStreamWatchResponse watch, Guid virtualId)
    {
        var sources = new List<MediaSourceInfo>();
        for (var i = 0; i < watch.Sources.Count; i++)
        {
            var src = watch.Sources[i];
            var streams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 1920, Height = 1080, IsDefault = true },
                new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "eng", IsDefault = true }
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
                Id = i == 0 ? virtualId.ToString("N") : $"{virtualId:N}_{i}",
                Name = $"{watch.Provider} ({src.Extractor} - {src.Quality})",
                Path = src.Url,
                Protocol = MediaProtocol.Http,
                Container = src.IsM3U8 ? "hls" : "mp4",
                IsRemote = true,
                SupportsDirectPlay = true,
                SupportsDirectStream = true,
                SupportsTranscoding = true,
                SupportsProbing = false,
                RequiredHttpHeaders = watch.Headers,
                MediaStreams = streams
            });
        }

        return sources;
    }

    private void EvictIfNeeded()
    {
        if (_entries.Count <= 2000) return;
        var cutoff = DateTime.UtcNow - EntryTtl;
        foreach (var kv in _entries)
        {
            if (kv.Value.CachedAtUtc < cutoff)
            {
                _entries.TryRemove(kv.Key, out _);
            }
        }
    }
}
