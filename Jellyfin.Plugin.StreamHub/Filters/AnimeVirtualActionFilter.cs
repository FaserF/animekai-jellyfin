using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.CloudStream;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Jellyfin.Plugin.StreamHub.Services;
using Jellyfin.Plugin.StreamHub.Virtual;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Filters;

/// <summary>
/// Server-side MVC action filter surfacing virtual Anime, Movies &amp; TV Series from Consumet/CloudStream
/// in native search (/Search/Hints, /Items), detail pages, seasons/episodes, PlaybackInfo,
/// AniSkip MediaSegments, and AniList/MAL/Simkl scrobbling.
/// </summary>
public sealed class AnimeVirtualActionFilter : IAsyncActionFilter
{
    private readonly CloudStreamGatewayClient _gateway;
    private readonly AnimeVirtualStore _store;
    private readonly AniSkipService _aniSkip;
    private readonly TrackerSyncService _tracker;
    private readonly ILibraryManager _libraryManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AnimeVirtualActionFilter> _logger;

    public AnimeVirtualActionFilter(
        CloudStreamGatewayClient gateway,
        AnimeVirtualStore store,
        AniSkipService aniSkip,
        TrackerSyncService tracker,
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        ILogger<AnimeVirtualActionFilter> logger)
    {
        _gateway = gateway;
        _store = store;
        _aniSkip = aniSkip;
        _tracker = tracker;
        _libraryManager = libraryManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var config = Config;
        if (!config.EnableVirtualCatalogMode)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var path = context.HttpContext.Request.Path.Value ?? string.Empty;
        var method = context.HttpContext.Request.Method;
        var ct = context.HttpContext.RequestAborted;

        // 1. Intercept virtual item lookups, hierarchy, artwork, playback, AniSkip segments, and scrobble
        if (TryExtractGuid(context, out var targetId) && _store.TryGet(targetId, out var entry))
        {
            if (path.Contains("/Images/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(entry.ImageUrl))
            {
                context.Result = new RedirectResult(entry.ImageUrl, permanent: false);
                return;
            }

            if (path.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase))
            {
                var epId = entry.Kind == AnimeVirtualKind.Movie ? await ResolveMovieEpisodeIdAsync(entry, ct).ConfigureAwait(false) : entry.ExternalId;
                var mediaId = entry.ParentShowId ?? entry.ExternalId;
                if (!string.IsNullOrWhiteSpace(epId))
                {
                    var watch = await _gateway.WatchEpisodeAsync(entry.Provider, epId, mediaId, ct).ConfigureAwait(false);
                    if (watch != null && watch.Sources.Count > 0)
                    {
                        var sources = AnimeVirtualStore.BuildMediaSources(watch, entry.VirtualId);
                        context.Result = new OkObjectResult(new PlaybackInfoResponse
                        {
                            MediaSources = sources,
                            PlaySessionId = Guid.NewGuid().ToString("N")
                        });
                        return;
                    }
                }
            }

            if (path.EndsWith("/Seasons", StringComparison.OrdinalIgnoreCase) && entry.Kind == AnimeVirtualKind.Series)
            {
                var info = entry.Info ?? await _gateway.GetMediaInfoAsync(entry.Provider, entry.ExternalId, ct).ConfigureAwait(false);
                if (info != null)
                {
                    _store.RegisterMediaInfo(info, entry.Provider, entry.ExternalId);
                    var seasons = info.Episodes.Select(e => e.Season).Distinct().OrderBy(s => s)
                        .Select(s => AnimeVirtualStore.ToBaseItemDto(_store.RegisterSeason(entry.Provider, entry.ExternalId, info.Title, s, info.Image)))
                        .ToArray();
                    context.Result = new OkObjectResult(new QueryResult<BaseItemDto>(seasons));
                    return;
                }
            }

            if (path.EndsWith("/Episodes", StringComparison.OrdinalIgnoreCase) && entry.Kind is AnimeVirtualKind.Series or AnimeVirtualKind.Season)
            {
                var showId = entry.Kind == AnimeVirtualKind.Season ? entry.ParentShowId! : entry.ExternalId;
                var info = entry.Info ?? await _gateway.GetMediaInfoAsync(entry.Provider, showId, ct).ConfigureAwait(false);
                if (info != null)
                {
                    var eps = info.Episodes
                        .Where(e => entry.Kind != AnimeVirtualKind.Season || e.Season == (entry.SeasonNumber ?? 1))
                        .Select(e => AnimeVirtualStore.ToBaseItemDto(_store.RegisterEpisode(entry.Provider, showId, info.Title, e, info.Image, info.Description)))
                        .ToArray();
                    context.Result = new OkObjectResult(new QueryResult<BaseItemDto>(eps));
                    return;
                }
            }

            if (path.Contains("/MediaSegments/", StringComparison.OrdinalIgnoreCase) && entry.Kind == AnimeVirtualKind.Episode && entry.EpisodeNumber is > 0 && !string.IsNullOrWhiteSpace(entry.SeriesTitle))
            {
                var segs = await FetchAniSkipSegmentsAsync(entry, ct).ConfigureAwait(false);
                context.Result = new OkObjectResult(new QueryResult<MediaSegmentDto>(segs));
                return;
            }

            if (HttpMethods.IsGet(method) && path.Contains("/Items/", StringComparison.OrdinalIgnoreCase) && !path.Contains("/Similar", StringComparison.OrdinalIgnoreCase))
            {
                if (entry.Kind is AnimeVirtualKind.Series or AnimeVirtualKind.Movie && entry.Info == null)
                {
                    var info = await _gateway.GetMediaInfoAsync(entry.Provider, entry.ExternalId, ct).ConfigureAwait(false);
                    if (info != null)
                    {
                        entry = _store.RegisterMediaInfo(info, entry.Provider, entry.ExternalId);
                    }
                }

                context.Result = new OkObjectResult(AnimeVirtualStore.ToBaseItemDto(entry));
                return;
            }
        }

        // Scrobble virtual episode completion to AniList/MAL/Simkl
        if (config.EnableTrackerSync &&
            HttpMethods.IsPost(method) &&
            path.EndsWith("/Sessions/Playing/Stopped", StringComparison.OrdinalIgnoreCase) &&
            context.ActionArguments.Values.FirstOrDefault() is MediaBrowser.Model.Session.PlaybackStopInfo stopInfo &&
            stopInfo.ItemId != Guid.Empty &&
            _store.TryGet(stopInfo.ItemId, out var stoppedEntry) &&
            stoppedEntry.Kind == AnimeVirtualKind.Episode &&
            stoppedEntry.EpisodeNumber is > 0 &&
            !string.IsNullOrWhiteSpace(stoppedEntry.SeriesTitle))
        {
            _ = _tracker.ScrobbleEpisodeAsync(config, stoppedEntry.SeriesTitle!, stoppedEntry.EpisodeNumber.Value, CancellationToken.None);
        }

        // 2. Intercept global search (/Search/Hints or /Items?searchTerm=...) in parallel
        var searchTerm = context.HttpContext.Request.Query["searchTerm"].FirstOrDefault();
        var isSearchRequest = config.EnableVirtualGlobalSearch &&
                              HttpMethods.IsGet(method) &&
                              !string.IsNullOrWhiteSpace(searchTerm) &&
                              searchTerm.Length >= 2 &&
                              (path.EndsWith("/Search/Hints", StringComparison.OrdinalIgnoreCase) ||
                               path.EndsWith("/Items", StringComparison.OrdinalIgnoreCase));

        Task<List<CloudStreamMediaItem>>? searchTask = null;
        if (isSearchRequest && !IsYouTubeExplicitQuery(searchTerm!))
        {
            searchTask = SearchWithTimeoutAsync(searchTerm!, config, ct);
        }

        await next().ConfigureAwait(false);

        if (searchTask == null || context.Result is not ObjectResult objResult)
        {
            return;
        }

        var hits = await searchTask.ConfigureAwait(false);
        if (hits.Count == 0)
        {
            return;
        }

        if (objResult.Value is SearchHintResult hintResult)
        {
            var existing = hintResult.SearchHints.Select(h => h.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = new List<SearchHint>();
            foreach (var item in hits)
            {
                if (existing.Contains(item.Title) && HasLocalMatch(item)) continue;
                var reg = _store.RegisterMediaItem(item);
                added.Add(new SearchHint
                {
                    Id = reg.VirtualId,
                    Name = $"{item.Title} [{item.Provider}]",
                    ProductionYear = reg.ProductionYear,
                    Type = reg.Kind == AnimeVirtualKind.Movie ? BaseItemKind.Movie : BaseItemKind.Series,
                    MediaType = MediaType.Video,
                    IsFolder = reg.Kind == AnimeVirtualKind.Series,
                    PrimaryImageTag = "ak-v1",
                    ChannelName = "AnimeKai"
                });
            }

            if (added.Count > 0)
            {
                objResult.Value = new SearchHintResult(
                    hintResult.SearchHints.Concat(added).ToList(),
                    hintResult.TotalRecordCount + added.Count);
            }
        }
        else if (objResult.Value is QueryResult<BaseItemDto> queryResult)
        {
            var existing = queryResult.Items.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = new List<BaseItemDto>();
            foreach (var item in hits)
            {
                if (existing.Contains(item.Title) && HasLocalMatch(item)) continue;
                added.Add(AnimeVirtualStore.ToBaseItemDto(_store.RegisterMediaItem(item)));
            }

            if (added.Count > 0)
            {
                queryResult.Items = queryResult.Items.Concat(added).ToArray();
                queryResult.TotalRecordCount += added.Count;
            }
        }
    }

    private async Task<string?> ResolveMovieEpisodeIdAsync(AnimeVirtualEntry entry, CancellationToken ct)
    {
        var info = entry.Info ?? await _gateway.GetMediaInfoAsync(entry.Provider, entry.ExternalId, ct).ConfigureAwait(false);
        return info?.Episodes.FirstOrDefault()?.Id ?? entry.ExternalId;
    }

    private async Task<MediaSegmentDto[]> FetchAniSkipSegmentsAsync(AnimeVirtualEntry entry, CancellationToken ct)
    {
        try
        {
            using var http = _httpClientFactory.CreateClient(nameof(AnimeVirtualActionFilter));
            var meta = await ConsumetMetadataEnricher.FetchAsync(http, entry.SeriesTitle!, _logger, ct).ConfigureAwait(false);
            if (meta?.MalId is not > 0)
            {
                return Array.Empty<MediaSegmentDto>();
            }

            var skips = await _aniSkip.GetSkipTimesAsync(meta.MalId.Value, entry.EpisodeNumber!.Value, ct).ConfigureAwait(false);
            return skips.Select(s => new MediaSegmentDto
            {
                Id = Guid.NewGuid(),
                ItemId = entry.VirtualId,
                Type = s.SkipType.Contains("ed", StringComparison.OrdinalIgnoreCase)
                    ? MediaSegmentType.Outro
                    : (s.SkipType.Equals("recap", StringComparison.OrdinalIgnoreCase) ? MediaSegmentType.Recap : MediaSegmentType.Intro),
                StartTicks = TimeSpan.FromSeconds(s.StartTime).Ticks,
                EndTicks = TimeSpan.FromSeconds(s.EndTime).Ticks
            }).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AniSkip lookup failed for virtual episode {Title}", entry.SeriesTitle);
            return Array.Empty<MediaSegmentDto>();
        }
    }

    private async Task<List<CloudStreamMediaItem>> SearchWithTimeoutAsync(string searchTerm, PluginConfiguration config, CancellationToken ct)
    {
        var key = searchTerm.Trim();
        if (_store.TryGetSearchCache(key, out var cached))
        {
            return cached;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Clamp(config.VirtualSearchTimeoutMs, 400, 5000));
            var results = await _gateway.SearchAsync(key, "all", cts.Token).ConfigureAwait(false);
            _store.SetSearchCache(key, results);
            return results;
        }
        catch (OperationCanceledException)
        {
            return new List<CloudStreamMediaItem>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AnimeKai virtual search failed for {Term}", key);
            return new List<CloudStreamMediaItem>();
        }
    }

    private bool HasLocalMatch(CloudStreamMediaItem item)
    {
        var isMovie = string.Equals(item.Type, "Movie", StringComparison.OrdinalIgnoreCase);
        var matches = _libraryManager.GetItemList(new InternalItemsQuery
        {
            Name = item.Title,
            IncludeItemTypes = new[] { isMovie ? BaseItemKind.Movie : BaseItemKind.Series },
            Limit = 1
        });
        return matches.Count > 0;
    }

    private static bool IsYouTubeExplicitQuery(string term) =>
        term.Contains("youtube", StringComparison.OrdinalIgnoreCase) ||
        System.Text.RegularExpressions.Regex.IsMatch(term, @"\byt\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool TryExtractGuid(ActionExecutingContext context, out Guid guid)
    {
        foreach (var key in new[] { "itemId", "seriesId", "id" })
        {
            if (context.ActionArguments.TryGetValue(key, out var val) && val is Guid g && g != Guid.Empty)
            {
                guid = g;
                return true;
            }

            if (context.RouteData.Values.TryGetValue(key, out var rv) && rv is string s && Guid.TryParse(s, out var parsed))
            {
                guid = parsed;
                return true;
            }
        }

        guid = Guid.Empty;
        return false;
    }
}
