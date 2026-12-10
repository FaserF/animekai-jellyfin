using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>
/// Client for fetching release data and stream references from rezeroperfect.run.
/// </summary>
public class RezeroApiClient : IRezeroApiClient
{
    private const string DefaultSiteBaseUrl = "https://rezeroperfect.run/";
    private const string DefaultHlsBaseUrl = "https://media.rezeroperfect.run/HLS/";
    private const string DefaultDownloadsBaseUrl = "https://media.rezeroperfect.run/downloads/";
    private const string DefaultTorrentsBaseUrl = "https://media.rezeroperfect.run/torrents/";

    private readonly HttpClient _httpClient;
    private readonly ILogger<RezeroApiClient> _logger;
    private readonly JsonSerializerOptions _jsonOptions;

    /// <summary>
    /// Initializes a new instance of the <see cref="RezeroApiClient"/> class.
    /// </summary>
    public RezeroApiClient(HttpClient httpClient, ILogger<RezeroApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        if (_httpClient.BaseAddress == null)
        {
            var baseUrl = EnsureTrailingSlash(Plugin.Instance?.Configuration?.ApiBaseUrl, DefaultSiteBaseUrl);
            _httpClient.BaseAddress = new Uri(baseUrl);
        }
    }

    /// <inheritdoc />
    public Task<VideosResponse?> GetArcsAsync(CancellationToken cancellationToken = default) =>
        FetchJsonWithCacheAsync<VideosResponse>("juicy_prototype/videos.json", "videos", cancellationToken);

    /// <inheritdoc />
    public Task<EpisodeDataResponse?> GetArcEpisodesAsync(string arcId, CancellationToken cancellationToken = default) =>
        FetchJsonWithCacheAsync<EpisodeDataResponse>($"episodes/{arcId}.json", $"ep_{arcId}", cancellationToken);

    /// <inheritdoc />
    public Task<UpdatesResponse?> GetUpdatesAsync(CancellationToken cancellationToken = default) =>
        FetchJsonWithCacheAsync<UpdatesResponse>("juicy_prototype/updates.json", "updates", cancellationToken);

    /// <inheritdoc />
    public Task<TorrentManifestDto?> GetTorrentManifestAsync(CancellationToken cancellationToken = default)
    {
        var torrentsBase = EnsureTrailingSlash(Plugin.Instance?.Configuration?.TorrentsBaseUrl, DefaultTorrentsBaseUrl);
        return FetchJsonWithCacheAsync<TorrentManifestDto>($"{torrentsBase}torrents.json", "torrents", cancellationToken);
    }

    private async Task<T?> FetchJsonWithCacheAsync<T>(string endpoint, string cacheKey, CancellationToken cancellationToken) where T : class
    {
        const string cacheDir = "/tmp/animekai-rezero-cache";
        var cachePath = Path.Combine(cacheDir, $"{cacheKey}.json");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
                using var response = await _httpClient.GetAsync(endpoint, timeoutCts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                    try
                    {
                        Directory.CreateDirectory(cacheDir);
                        await File.WriteAllTextAsync(cachePath, json, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogDebug("Could not write Re:Zero cache {Path}: {Msg}", cachePath, ex.Message);
                    }

                    return JsonSerializer.Deserialize<T>(json, _jsonOptions);
                }

                if ((int)response.StatusCode != 429 && (int)response.StatusCode < 500)
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt == 0)
            {
                _logger.LogDebug("Transient error fetching {Endpoint}: {Message}; retrying.", endpoint, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Re:Zero upstream {Endpoint} unavailable ({Message}); falling back to local cache.", endpoint, ex.Message);
            }

            if (attempt == 0)
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }
        }

        if (File.Exists(cachePath))
        {
            try
            {
                var cachedJson = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Deserialize<T>(cachedJson, _jsonOptions);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                _logger.LogDebug("Ignoring stale Re:Zero cache {Path}: {Msg}", cachePath, ex.Message);
            }
        }

        return null;
    }

    /// <inheritdoc />
    public string? ResolveDownloadUrl(
        EpisodeDto episode,
        ArcDto arc,
        string language,
        string captions)
    {
        var relativePath = SelectRelativeSourcePath(episode, language, captions, "1080p");
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var downloadsBase = EnsureTrailingSlash(Plugin.Instance?.Configuration?.DownloadsBaseUrl, DefaultDownloadsBaseUrl);
        return BuildDirectMp4Url(relativePath, downloadsBase);
    }

    /// <inheritdoc />
    public string? ResolveStreamUrl(
        EpisodeDto episode,
        ArcDto arc,
        string language,
        string captions,
        string quality,
        string format)
    {
        var relativePath = SelectRelativeSourcePath(episode, language, captions, quality);
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var hlsBase = EnsureTrailingSlash(Plugin.Instance?.Configuration?.HlsBaseUrl, DefaultHlsBaseUrl);
        var downloadsBase = EnsureTrailingSlash(Plugin.Instance?.Configuration?.DownloadsBaseUrl, DefaultDownloadsBaseUrl);

        // Direct MP4 requested or default
        if (string.Equals(format, "direct_mp4", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(format, "hls_direct", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(format))
        {
            if (BuildDirectMp4Url(relativePath, downloadsBase) is { } directMp4Url)
            {
                return directMp4Url;
            }
        }

        // HLS Auto requested (adaptive bitrate master playlist)
        if (string.Equals(format, "hls_auto", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(quality, "auto", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(format, "hls", StringComparison.OrdinalIgnoreCase))
        {
            var autoPath = Regex.Replace(relativePath, @"/(1080p|720p|480p)/", "/auto/", RegexOptions.IgnoreCase);
            return autoPath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? autoPath
                : $"{hlsBase}{autoPath.TrimStart('/')}";
        }

        // Fallback or specific HLS resolution requested
        return relativePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? relativePath
            : $"{hlsBase}{relativePath.TrimStart('/')}";
    }

    private static string? SelectRelativeSourcePath(
        EpisodeDto episode,
        string language,
        string captions,
        string preferredQuality)
    {
        if (episode.Sources == null || episode.Sources.Count == 0)
        {
            return null;
        }

        Dictionary<string, Dictionary<string, string>>? captionDict = null;
        var lang = string.IsNullOrWhiteSpace(language) ? "both" : language.Trim().ToLowerInvariant();
        if (lang == "both")
        {
            if (!episode.Sources.TryGetValue("jp", out captionDict) &&
                !episode.Sources.TryGetValue("en", out captionDict))
            {
                foreach (var kvp in episode.Sources)
                {
                    captionDict = kvp.Value;
                    break;
                }
            }
        }
        else if (!episode.Sources.TryGetValue(lang, out captionDict))
        {
            foreach (var kvp in episode.Sources)
            {
                captionDict = kvp.Value;
                break;
            }
        }

        if (captionDict == null || captionDict.Count == 0)
        {
            return null;
        }

        Dictionary<string, string>? resolutionDict = null;
        var cap = string.IsNullOrWhiteSpace(captions) ? "both" : captions.Trim().ToLowerInvariant();
        if (cap == "clean" || cap == "off")
        {
            if (!captionDict.TryGetValue("off", out resolutionDict))
            {
                captionDict.TryGetValue("cc", out resolutionDict);
            }
        }
        else
        {
            if (!captionDict.TryGetValue("cc", out resolutionDict))
            {
                captionDict.TryGetValue("off", out resolutionDict);
            }
        }

        if (resolutionDict == null || resolutionDict.Count == 0)
        {
            return null;
        }

        if (!resolutionDict.TryGetValue(preferredQuality, out var relativePath) &&
            !resolutionDict.TryGetValue("1080p", out relativePath) &&
            !resolutionDict.TryGetValue("720p", out relativePath) &&
            !resolutionDict.TryGetValue("auto", out relativePath) &&
            !resolutionDict.TryGetValue("480p", out relativePath))
        {
            foreach (var val in resolutionDict.Values)
            {
                if (!string.IsNullOrWhiteSpace(val))
                {
                    relativePath = val;
                    break;
                }
            }
        }

        return string.IsNullOrWhiteSpace(relativePath) ? null : relativePath;
    }

    private static string? BuildDirectMp4Url(string relativePath, string downloadsBase)
    {
        var parts = relativePath.Split('?')[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 5 && parts[^1] == "index.m3u8")
        {
            var arcPart = parts[^5];
            var epPart = parts[^4];
            var namePart = parts[^2];
            return $"{downloadsBase}{arcPart}/{epPart}/{namePart}.mp4";
        }

        return null;
    }

    private static string EnsureTrailingSlash(string? url, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(url) ? fallback : url.Trim();
        return value.EndsWith('/') ? value : value + "/";
    }
}
