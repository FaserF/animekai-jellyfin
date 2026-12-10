using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Resolves YouTube Fan-Dub episodes (via FaserF's Jellyfin.Plugin.YouTube API) when Consumet lacks an English dub.
/// Supports curated/user-configured Show-to-Playlist overrides as well as strict episode-numbered auto-search.
/// </summary>
public class YouTubeFanDubService
{
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, List<YtVideoDto> Items)> PlaylistCache = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _pluginUnavailableUntilUtc = DateTime.MinValue;

    private static readonly Regex RangeOrCompilationRegex = new(
        @"(?:\bFULL\s+(?:ENG\s+)?DUB\b|\bCOMPLETE\s+SERIES\b|\bFULL\s+VERSION\b|\bS\d+\s*\+\s*S\d+\b|\bEP?\s*0*\d+\s*[-–~]\s*0*\d+\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SeasonEpisodeRegex = new(
        @"(?:\bS(?:eason)?\s*0*(\d+)(?!\d)).*?(?:\bEP(?:ISODE)?|\bE)\s*0*(\d+)(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EpisodeNumberRegex = new(
        @"(?:\bEP(?:ISODE)?\s*0*(\d+)|\bE0*(\d+))(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DisallowedTitleRegex = new(
        @"\b(recap|reaction|review|trailer|teaser|opening|ending|ost|amv|hindi|tagalog|indo|malay|clip|scene)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _httpClient;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<YouTubeFanDubService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="YouTubeFanDubService"/> class.
    /// </summary>
    public YouTubeFanDubService(HttpClient httpClient, ILibraryManager libraryManager, ILogger<YouTubeFanDubService> logger)
    {
        _httpClient = httpClient;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Resolves a matching YouTube Fan-Dub video for the given Jellyfin episode.
    /// </summary>
    public async Task<YouTubeFanDubMatch?> ResolveEpisodeAsync(
        Episode episode,
        int? consumetDurationSeconds,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        if (!config.EnableYouTubeFanDubFallback || DateTime.UtcNow < _pluginUnavailableUntilUtc)
        {
            return null;
        }

        var seriesName = episode.SeriesName ?? episode.Series?.Name ?? string.Empty;
        if (string.IsNullOrWhiteSpace(seriesName))
        {
            return null;
        }

        var seasonNum = episode.ParentIndexNumber ?? 1;
        var epNum = episode.IndexNumber ?? 0;
        if (epNum <= 0)
        {
            return null;
        }

        var absEpNum = ComputeAbsoluteEpisodeNumber(episode, seasonNum, epNum);
        var baseUrl = NormalizeBaseUrl(config.YouTubePluginBaseUrl);
        var overrides = ParsePlaylistOverrides(config.YouTubeFanDubPlaylists);

        YtVideoDto? matchedVideo = null;
        var matchedPlaylistId = FindMatchingPlaylistId(seriesName, episode.Series, overrides);
        if (!string.IsNullOrWhiteSpace(matchedPlaylistId))
        {
            var playlistItems = await FetchPlaylistAsync(baseUrl, matchedPlaylistId, cancellationToken).ConfigureAwait(false);
            matchedVideo = MatchEpisodeFromList(playlistItems, seasonNum, epNum, absEpNum);
        }

        if (matchedVideo == null && config.EnableYouTubeFanDubAutoSearch)
        {
            matchedVideo = await SearchEpisodeAsync(baseUrl, seriesName, seasonNum, epNum, absEpNum, consumetDurationSeconds, cancellationToken).ConfigureAwait(false);
        }

        if (matchedVideo == null || string.IsNullOrWhiteSpace(matchedVideo.VideoId))
        {
            return null;
        }

        var useMux = ShouldUseAudioMux(config.YouTubeFanDubMode, matchedVideo.DurationSeconds, consumetDurationSeconds);
        return new YouTubeFanDubMatch(
            matchedVideo.VideoId,
            matchedVideo.Title,
            matchedVideo.DurationSeconds,
            useMux);
    }

    internal int ComputeAbsoluteEpisodeNumber(Episode episode, int seasonNum, int epNum)
    {
        if (seasonNum <= 1 || episode.SeriesId == Guid.Empty)
        {
            return epNum;
        }

        try
        {
            var siblings = _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { episode.SeriesId },
                IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Episode },
                Recursive = true
            });

            var priorCount = siblings
                .OfType<Episode>()
                .Where(e => (e.ParentIndexNumber ?? 1) > 0 && (e.ParentIndexNumber ?? 1) < seasonNum)
                .Count();

            return priorCount > 0 ? priorCount + epNum : epNum;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not compute absolute episode offset for {Series} S{S:D2}E{E:D2}", episode.SeriesName, seasonNum, epNum);
            return epNum;
        }
    }

    internal static Dictionary<string, string> ParsePlaylistOverrides(string? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return map;
        }

        var entries = raw.Split(new[] { '\r', '\n', ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            var idx = entry.IndexOf('=', StringComparison.Ordinal);
            if (idx <= 0 || idx >= entry.Length - 1)
            {
                continue;
            }

            var key = NormalizeTitle(entry[..idx]);
            var val = entry[(idx + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
            {
                map[key] = val;
            }
        }

        return map;
    }

    internal static string? FindMatchingPlaylistId(string seriesName, Series? series, IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.Count == 0)
        {
            return null;
        }

        var normSeries = NormalizeTitle(seriesName);
        if (overrides.TryGetValue(normSeries, out var direct))
        {
            return direct;
        }

        if (series?.ProviderIds != null)
        {
            foreach (var kv in series.ProviderIds)
            {
                var pidKey = NormalizeTitle($"{kv.Key}:{kv.Value}");
                if (overrides.TryGetValue(pidKey, out var pidMatch))
                {
                    return pidMatch;
                }
            }
        }

        return null;
    }

    internal static YtVideoDto? MatchEpisodeFromList(IReadOnlyList<YtVideoDto> items, int seasonNum, int epNum, int absEpNum)
    {
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.VideoId) || string.IsNullOrWhiteSpace(item.Title))
            {
                continue;
            }

            if (RangeOrCompilationRegex.IsMatch(item.Title))
            {
                continue;
            }

            var (parsedSeason, parsedEp) = TryParseEpisodeNumber(item.Title);
            if (!parsedEp.HasValue)
            {
                continue;
            }

            if (parsedSeason.HasValue && parsedSeason.Value == seasonNum && parsedEp.Value == epNum)
            {
                return item;
            }

            if (!parsedSeason.HasValue && parsedEp.Value == absEpNum)
            {
                return item;
            }
        }

        return null;
    }

    internal static (int? Season, int? Episode) TryParseEpisodeNumber(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || RangeOrCompilationRegex.IsMatch(title))
        {
            return (null, null);
        }

        var seMatch = SeasonEpisodeRegex.Match(title);
        if (seMatch.Success &&
            int.TryParse(seMatch.Groups[1].Value, out var sNum) &&
            int.TryParse(seMatch.Groups[2].Value, out var eNum))
        {
            return (sNum, eNum);
        }

        var epMatch = EpisodeNumberRegex.Match(title);
        if (epMatch.Success)
        {
            var raw = !string.IsNullOrEmpty(epMatch.Groups[1].Value) ? epMatch.Groups[1].Value : epMatch.Groups[2].Value;
            if (int.TryParse(raw, out var ep))
            {
                return (null, ep);
            }
        }

        return (null, null);
    }

    internal static bool ShouldUseAudioMux(string? mode, long ytDurationSeconds, int? consumetDurationSeconds)
    {
        if (string.Equals(mode, "Standalone", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(mode, "AudioMux", StringComparison.OrdinalIgnoreCase))
        {
            return ytDurationSeconds > 0;
        }

        // Hybrid (default): mux only when durations align closely (<= 5s difference)
        return consumetDurationSeconds is > 0
            && ytDurationSeconds > 0
            && Math.Abs(ytDurationSeconds - consumetDurationSeconds.Value) <= 5;
    }

    private async Task<List<YtVideoDto>> FetchPlaylistAsync(string baseUrl, string playlistId, CancellationToken cancellationToken)
    {
        if (PlaylistCache.TryGetValue(playlistId, out var cached) && DateTime.UtcNow < cached.ExpiresUtc)
        {
            return cached.Items;
        }

        var url = $"{baseUrl}/api/youtubePlugin/playlist/{Uri.EscapeDataString(playlistId)}?maxResults=100";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await _httpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                _pluginUnavailableUntilUtc = DateTime.UtcNow.AddMinutes(10);
                return new List<YtVideoDto>();
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new List<YtVideoDto>();
            }

            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var payload = JsonSerializer.Deserialize<YtPlaylistResponse>(json, JsonOptions);
            var items = payload?.Items ?? new List<YtVideoDto>();
            if (items.Count > 0)
            {
                PlaylistCache[playlistId] = (DateTime.UtcNow.AddMinutes(30), items);
            }

            return items;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "YouTube plugin unreachable at {Url}; pausing YouTube fallback for 10m", baseUrl);
            _pluginUnavailableUntilUtc = DateTime.UtcNow.AddMinutes(10);
            return new List<YtVideoDto>();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new List<YtVideoDto>();
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Failed parsing YouTube playlist response for {PlaylistId}", playlistId);
            return new List<YtVideoDto>();
        }
    }

    private async Task<YtVideoDto?> SearchEpisodeAsync(
        string baseUrl,
        string seriesName,
        int seasonNum,
        int epNum,
        int absEpNum,
        int? consumetDurationSeconds,
        CancellationToken cancellationToken)
    {
        var cleanSeries = Regex.Replace(seriesName, @"\(\d{4}\)", string.Empty).Trim();
        var query = $"{cleanSeries} EP{absEpNum:D2} ENG DUB";
        var url = $"{baseUrl}/api/youtubePlugin/search?q={Uri.EscapeDataString(query)}&includeNonLocal=true&limit=8";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await _httpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                _pluginUnavailableUntilUtc = DateTime.UtcNow.AddMinutes(10);
                return null;
            }

            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var payload = JsonSerializer.Deserialize<YtSearchResponse>(json, JsonOptions);
            var items = payload?.Items ?? new List<YtVideoDto>();
            var requiredWords = NormalizeTitle(cleanSeries)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length >= 3)
                .Take(3)
                .ToArray();

            var filtered = items.Where(v =>
            {
                if (string.IsNullOrWhiteSpace(v.VideoId) || string.IsNullOrWhiteSpace(v.Title))
                {
                    return false;
                }

                if (RangeOrCompilationRegex.IsMatch(v.Title) || DisallowedTitleRegex.IsMatch(v.Title))
                {
                    return false;
                }

                if (!v.Title.Contains("dub", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var normTitle = NormalizeTitle(v.Title);
                if (requiredWords.Length > 0 && requiredWords.Count(w => normTitle.Contains(w, StringComparison.Ordinal)) < Math.Min(2, requiredWords.Length))
                {
                    return false;
                }

                if (consumetDurationSeconds is > 0 && v.DurationSeconds > 0)
                {
                    var minDur = consumetDurationSeconds.Value * 0.80;
                    var maxDur = consumetDurationSeconds.Value * 1.20;
                    if (v.DurationSeconds < minDur || v.DurationSeconds > maxDur || v.DurationSeconds < 300)
                    {
                        return false;
                    }
                }

                return true;
            }).ToList();

            return MatchEpisodeFromList(filtered, seasonNum, epNum, absEpNum);
        }
        catch (HttpRequestException)
        {
            _pluginUnavailableUntilUtc = DateTime.UtcNow.AddMinutes(10);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NormalizeBaseUrl(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? "http://127.0.0.1:8096" : raw.Trim().TrimEnd('/');

    internal static string NormalizeTitle(string input) =>
        Regex.Replace(Regex.Replace(input, @"\(\d{4}\)", string.Empty), @"[^a-zA-Z0-9:]+", " ")
            .Trim()
            .ToLowerInvariant();
}

/// <summary>
/// Resolved YouTube Fan-Dub match for an episode.
/// </summary>
public sealed record YouTubeFanDubMatch(string VideoId, string Title, long DurationSeconds, bool UseAudioMux);

internal sealed class YtPlaylistResponse
{
    [JsonPropertyName("items")]
    public List<YtVideoDto> Items { get; set; } = new();
}

internal sealed class YtSearchResponse
{
    [JsonPropertyName("items")]
    public List<YtVideoDto> Items { get; set; } = new();
}

internal sealed class YtVideoDto
{
    [JsonPropertyName("videoId")]
    public string VideoId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("durationSeconds")]
    public long DurationSeconds { get; set; }

    [JsonPropertyName("channelTitle")]
    public string ChannelTitle { get; set; } = string.Empty;
}
