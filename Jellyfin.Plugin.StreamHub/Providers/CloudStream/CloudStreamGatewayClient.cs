using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.CloudStream;

/// <summary>
/// Universal async HTTP client for consumet-proxy's CloudStream-compatible /cs/* endpoints.
/// </summary>
public class CloudStreamGatewayClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<CloudStreamGatewayClient> _logger;

    public CloudStreamGatewayClient(HttpClient httpClient, ILogger<CloudStreamGatewayClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    private string GetBaseUrl()
    {
        var raw = Plugin.Instance?.Configuration?.ConsumetApiUrl;
        return string.IsNullOrWhiteSpace(raw) ? "http://consumet-proxy:3000" : raw.TrimEnd('/');
    }

    private HttpRequestMessage CreateRequest(string relativePathAndQuery)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{GetBaseUrl()}{relativePathAndQuery}");
        var apiKey = Plugin.Instance?.Configuration?.ConsumetProxyApiKey;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        }
        return req;
    }

    public async Task<List<CloudStreamMediaItem>> GetFeedsAsync(string type, string category, int page, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        var providers = Uri.EscapeDataString(cfg?.CloudStreamEnabledProviders ?? string.Empty);
        var url = $"/cs/feeds?type={Uri.EscapeDataString(type)}&category={Uri.EscapeDataString(category)}&page={page}&providers={providers}";
        try
        {
            using var req = CreateRequest(url);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new List<CloudStreamMediaItem>();
            var payload = await resp.Content.ReadFromJsonAsync<CloudStreamFeedResponse>(cancellationToken: ct).ConfigureAwait(false);
            return payload?.Results ?? new List<CloudStreamMediaItem>();
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
        {
            _logger.LogWarning(ex, "CloudStream feed request failed for {Category}", category);
            return new List<CloudStreamMediaItem>();
        }
    }

    public async Task<List<CloudStreamMediaItem>> SearchAsync(string query, string type, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return new List<CloudStreamMediaItem>();
        var cfg = Plugin.Instance?.Configuration;
        var providers = Uri.EscapeDataString(cfg?.CloudStreamEnabledProviders ?? string.Empty);
        var url = $"/cs/search?q={Uri.EscapeDataString(query)}&type={Uri.EscapeDataString(type)}&providers={providers}";
        try
        {
            using var req = CreateRequest(url);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new List<CloudStreamMediaItem>();
            var payload = await resp.Content.ReadFromJsonAsync<CloudStreamFeedResponse>(cancellationToken: ct).ConfigureAwait(false);
            return payload?.Results ?? new List<CloudStreamMediaItem>();
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
        {
            _logger.LogWarning(ex, "CloudStream search failed for {Query}", query);
            return new List<CloudStreamMediaItem>();
        }
    }

    public async Task<CloudStreamMediaInfo?> GetMediaInfoAsync(string provider, string id, CancellationToken ct)
    {
        var url = $"/cs/info?provider={Uri.EscapeDataString(provider)}&id={Uri.EscapeDataString(id)}";
        try
        {
            using var req = CreateRequest(url);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<CloudStreamMediaInfo>(cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
        {
            _logger.LogWarning(ex, "CloudStream info failed for {Provider}/{Id}", provider, id);
            return null;
        }
    }

    public async Task<CloudStreamWatchResponse?> WatchEpisodeAsync(string provider, string episodeId, string? mediaId, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        var fallback = cfg?.EnableExtractorFallback ?? false;
        var extractors = Uri.EscapeDataString(cfg?.CloudStreamEnabledExtractors ?? string.Empty);
        var mediaParam = string.IsNullOrWhiteSpace(mediaId) ? string.Empty : $"&mediaId={Uri.EscapeDataString(mediaId)}";
        var url = $"/cs/watch?provider={Uri.EscapeDataString(provider)}&episodeId={Uri.EscapeDataString(episodeId)}{mediaParam}&fallback={(fallback ? "true" : "false")}&extractors={extractors}";
        try
        {
            using var req = CreateRequest(url);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<CloudStreamWatchResponse>(cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
        {
            _logger.LogWarning(ex, "CloudStream watch failed for {Provider}/{EpisodeId}", provider, episodeId);
            return null;
        }
    }
}

public class CloudStreamFeedResponse
{
    [JsonPropertyName("results")]
    public List<CloudStreamMediaItem> Results { get; set; } = new();
}

public class CloudStreamMediaItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("releaseDate")]
    public string? ReleaseDate { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "Anime";

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "hianime";
}

public class CloudStreamMediaInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("genres")]
    public List<string> Genres { get; set; } = new();

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "Anime";

    [JsonPropertyName("episodes")]
    public List<CloudStreamEpisode> Episodes { get; set; } = new();
}

public class CloudStreamEpisode
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("number")]
    public int Number { get; set; }

    [JsonPropertyName("season")]
    public int Season { get; set; } = 1;
}

public class CloudStreamWatchResponse
{
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "Anime";

    [JsonPropertyName("headers")]
    public Dictionary<string, string> Headers { get; set; } = new();

    [JsonPropertyName("sources")]
    public List<CloudStreamSource> Sources { get; set; } = new();

    [JsonPropertyName("subtitles")]
    public List<CloudStreamSubtitle> Subtitles { get; set; } = new();

    [JsonPropertyName("fallbackUsed")]
    public bool FallbackUsed { get; set; }
}

public class CloudStreamSource
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("quality")]
    public string Quality { get; set; } = "auto";

    [JsonPropertyName("isM3U8")]
    public bool IsM3U8 { get; set; }

    [JsonPropertyName("extractor")]
    public string Extractor { get; set; } = string.Empty;
}

public class CloudStreamSubtitle
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("lang")]
    public string Lang { get; set; } = "English";
}
