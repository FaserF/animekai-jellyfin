using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Providers.Movies;

/// <summary>
/// Authenticated HTTPS/Proxy client for Movie and TV Show metadata and HLS stream resolution via consumet-proxy.
/// </summary>
public class MovieTvConsumetClient
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _httpClient;
    private readonly ILogger<MovieTvConsumetClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MovieTvConsumetClient"/> class.
    /// </summary>
    public MovieTvConsumetClient(HttpClient httpClient, ILogger<MovieTvConsumetClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<List<MovieSearchResult>> SearchAsync(
        PluginConfiguration config,
        string query,
        string? providerOverride = null,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = ResolveBaseUrl(config);
        if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrWhiteSpace(query))
        {
            return new List<MovieSearchResult>();
        }

        var providers = string.IsNullOrWhiteSpace(providerOverride) ? config.MovieProvidersPriority : providerOverride;
        var url = $"{baseUrl}movies/search?q={Uri.EscapeDataString(query)}&provider={Uri.EscapeDataString(providers ?? "flixhq")}";
        var resp = await GetJsonAsync<MovieSearchResponse>(url, config, cancellationToken).ConfigureAwait(false);
        return resp?.Results ?? new List<MovieSearchResult>();
    }

    public async Task<List<MovieSearchResult>> GetTrendingAsync(
        PluginConfiguration config,
        string type,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = ResolveBaseUrl(config);
        if (string.IsNullOrEmpty(baseUrl))
        {
            return new List<MovieSearchResult>();
        }

        var primary = (config.MovieProvidersPriority ?? "flixhq").Split(',')[0].Trim().ToLowerInvariant();
        var url = $"{baseUrl}movies/trending?type={Uri.EscapeDataString(type)}&provider={Uri.EscapeDataString(primary)}";
        var resp = await GetJsonAsync<MovieSearchResponse>(url, config, cancellationToken).ConfigureAwait(false);
        return resp?.Results ?? new List<MovieSearchResult>();
    }

    public async Task<MovieMediaInfo?> GetMediaInfoAsync(
        PluginConfiguration config,
        string id,
        string provider,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = ResolveBaseUrl(config);
        if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var url = $"{baseUrl}movies/info?id={Uri.EscapeDataString(id)}&provider={Uri.EscapeDataString(provider)}";
        return await GetJsonAsync<MovieMediaInfo>(url, config, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MovieWatchResponse?> GetWatchAsync(
        PluginConfiguration config,
        string episodeId,
        string mediaId,
        string provider,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = ResolveBaseUrl(config);
        if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrWhiteSpace(episodeId))
        {
            return null;
        }

        var url = $"{baseUrl}movies/watch?episodeId={Uri.EscapeDataString(episodeId)}&mediaId={Uri.EscapeDataString(mediaId ?? string.Empty)}&provider={Uri.EscapeDataString(provider)}";
        return await GetJsonAsync<MovieWatchResponse>(url, config, cancellationToken).ConfigureAwait(false);
    }

    private static string ResolveBaseUrl(PluginConfiguration config)
    {
        var raw = (config.ConsumetApiUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        return raw.EndsWith('/') ? raw : raw + "/";
    }

    private async Task<T?> GetJsonAsync<T>(string url, PluginConfiguration config, CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(config.ConsumetProxyApiKey))
            {
                req.Headers.Add("X-Proxy-Api-Key", config.ConsumetProxyApiKey);
            }

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("MovieTvConsumetClient HTTP {Status} for {Url}", (int)resp.StatusCode, url);
                return default;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MovieTvConsumetClient request failed for {Url}", url);
            return default;
        }
    }
}

public class MovieSearchResponse
{
    [JsonPropertyName("results")]
    public List<MovieSearchResult> Results { get; set; } = new();
}

public class MovieSearchResult
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "Movie";

    [JsonPropertyName("releaseDate")]
    public string? ReleaseDate { get; set; }

    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "flixhq";
}

public class MovieMediaInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("releaseDate")]
    public string? ReleaseDate { get; set; }

    [JsonPropertyName("episodes")]
    public List<MovieEpisodeInfo> Episodes { get; set; } = new();
}

public class MovieEpisodeInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("number")]
    public int? Number { get; set; }

    [JsonPropertyName("season")]
    public int? Season { get; set; }
}

public class MovieWatchResponse
{
    [JsonPropertyName("sources")]
    public List<MovieVideoSource> Sources { get; set; } = new();

    [JsonPropertyName("subtitles")]
    public List<MovieSubtitleTrack> Subtitles { get; set; } = new();
}

public class MovieVideoSource
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("quality")]
    public string? Quality { get; set; }

    [JsonPropertyName("isM3U8")]
    public bool IsM3U8 { get; set; }
}

public class MovieSubtitleTrack
{
    [JsonPropertyName("lang")]
    public string Lang { get; set; } = "Unknown";

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}
