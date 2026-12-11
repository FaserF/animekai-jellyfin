using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Media discovery item returned by Seerr or Jikan fallback.
/// </summary>
public sealed record AnimeDiscoverItem(
    string Id,
    string Title,
    string? Overview,
    string? PosterUrl,
    double? Rating,
    int? Year,
    string Source,
    string? Slug,
    string MediaType = "tv",
    int? VoteCount = null,
    string? OriginalLanguage = null,
    IReadOnlyList<int>? GenreIds = null,
    bool AlreadyInSeerr = false);

/// <summary>
/// Bridge to Seerr (Jellyseerr) API for anime-filtered discovery, request tracking, and notifications,
/// with automatic Jikan v4 fallback when Seerr is not configured.
/// </summary>
public class SeerrBridgeService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<SeerrBridgeService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeerrBridgeService"/> class.
    /// </summary>
    public SeerrBridgeService(HttpClient httpClient, ILogger<SeerrBridgeService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// Discovers or searches anime via Seerr (genre=16 Animation) or Jikan v4 fallback.
    /// </summary>
    public async Task<IReadOnlyList<AnimeDiscoverItem>> DiscoverAnimeAsync(
        string? query,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(config.SeerrUrl) && !string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            var seerrItems = await QuerySeerrAsync(query, config, cancellationToken).ConfigureAwait(false);
            if (seerrItems.Count > 0)
            {
                return seerrItems;
            }
        }

        return await QueryJikanAsync(query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches Seerr (/api/v1/search) for any movie or TV series without forcing an anime genre filter.
    /// </summary>
    public async Task<IReadOnlyList<AnimeDiscoverItem>> SearchMediaAsync(
        string query,
        string? mediaType,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) ||
            string.IsNullOrWhiteSpace(config.SeerrUrl) ||
            string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return Array.Empty<AnimeDiscoverItem>();
        }

        var endpoint = $"{config.SeerrUrl.TrimEnd('/')}/api/v1/search?query={Uri.EscapeDataString(query)}";
        var items = await FetchSeerrListAsync(endpoint, config, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return items;
        }

        var expected = string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "tv";
        return items.FindAll(i => string.Equals(i.MediaType, expected, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Discovers movies or TV series via Seerr (/api/v1/discover/movies or /discover/tv) with full metadata.
    /// </summary>
    public async Task<IReadOnlyList<AnimeDiscoverItem>> DiscoverMediaAsync(
        string mediaType,
        PluginConfiguration config,
        CancellationToken cancellationToken = default,
        int page = 1,
        string sortBy = "popularity.desc")
    {
        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return Array.Empty<AnimeDiscoverItem>();
        }

        var kind = string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movies" : "tv";
        var defaultType = kind == "movies" ? "movie" : "tv";
        var endpoint = $"{config.SeerrUrl.TrimEnd('/')}/api/v1/discover/{kind}?sortBy={Uri.EscapeDataString(sortBy)}&page={Math.Max(1, page)}";

        return await FetchSeerrListAsync(endpoint, config, defaultType, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches TMDb/Seerr recommended titles for a watched seed item (/api/v1/movie/{id}/recommendations or /tv/{id}/recommendations).
    /// </summary>
    public async Task<IReadOnlyList<AnimeDiscoverItem>> GetRecommendationsAsync(
        int tmdbId,
        string mediaType,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        if (tmdbId <= 0 || string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return Array.Empty<AnimeDiscoverItem>();
        }

        var kind = string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "tv";
        var endpoint = $"{config.SeerrUrl.TrimEnd('/')}/api/v1/{kind}/{tmdbId}/recommendations";
        return await FetchSeerrListAsync(endpoint, config, kind, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches TMDb/Seerr similar titles for a watched seed item (/api/v1/movie/{id}/similar or /tv/{id}/similar).
    /// </summary>
    public async Task<IReadOnlyList<AnimeDiscoverItem>> GetSimilarAsync(
        int tmdbId,
        string mediaType,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        if (tmdbId <= 0 || string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return Array.Empty<AnimeDiscoverItem>();
        }

        var kind = string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "tv";
        var endpoint = $"{config.SeerrUrl.TrimEnd('/')}/api/v1/{kind}/{tmdbId}/similar";
        return await FetchSeerrListAsync(endpoint, config, kind, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Submits a movie or TV request to Seerr (/api/v1/request).
    /// </summary>
    public async Task<bool> RequestMediaAsync(
        string title,
        int tmdbId,
        string mediaType,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey) || tmdbId <= 0)
        {
            return false;
        }

        var isMovie = string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase);
        try
        {
            var baseUrl = config.SeerrUrl.TrimEnd('/');
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/request");
            req.Headers.Add("X-Api-Key", config.SeerrApiKey);
            object payloadObj;
            if (isMovie)
            {
                var animeRouting = await TryResolveAnimeMovieRoutingAsync(baseUrl, config.SeerrApiKey, tmdbId, cancellationToken).ConfigureAwait(false);
                payloadObj = animeRouting is { } r
                    ? new { mediaType = "movie", mediaId = tmdbId, serverId = r.ServerId, profileId = r.ProfileId, rootFolder = r.RootFolder }
                    : new { mediaType = "movie", mediaId = tmdbId };
            }
            else
            {
                payloadObj = new { mediaType = "tv", mediaId = tmdbId, seasons = new[] { 1 } };
            }
            req.Content = new StringContent(JsonSerializer.Serialize(payloadObj), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Seerr {MediaType} request for {Title} (TMDB {TmdbId}): {Status}", isMovie ? "movie" : "tv", title, tmdbId, resp.StatusCode);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Seerr request failed for {Title}", title);
            return false;
        }
    }

    /// <summary>
    /// Registers or notifies a fulfilled anime request in Seerr if configured.
    /// </summary>
    public async Task<bool> NotifyFulfilledAsync(
        string title,
        int? tmdbId,
        string username,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        if (!config.EnableNotifications ||
            string.IsNullOrWhiteSpace(config.SeerrUrl) ||
            string.IsNullOrWhiteSpace(config.SeerrApiKey) ||
            !tmdbId.HasValue)
        {
            return false;
        }

        try
        {
            var baseUrl = config.SeerrUrl.TrimEnd('/');
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/request");
            req.Headers.Add("X-Api-Key", config.SeerrApiKey);
            var payload = JsonSerializer.Serialize(new
            {
                mediaType = "tv",
                mediaId = tmdbId.Value,
                seasons = new[] { 1 }
            });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Seerr request notification for {Title} ({User}): {Status}", title, username, resp.StatusCode);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Seerr notification failed for {Title}", title);
            return false;
        }
    }

    private async Task<List<AnimeDiscoverItem>> QuerySeerrAsync(
        string? query,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var baseUrl = config.SeerrUrl.TrimEnd('/');
        var endpoint = string.IsNullOrWhiteSpace(query)
            ? $"{baseUrl}/api/v1/discover/tv?genre=16&sortBy=popularity.desc"
            : $"{baseUrl}/api/v1/search?query={Uri.EscapeDataString(query)}";
        return await FetchSeerrListAsync(endpoint, config, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<AnimeDiscoverItem>> FetchSeerrListAsync(
        string endpoint,
        PluginConfiguration config,
        string? defaultMediaType,
        CancellationToken cancellationToken)
    {
        var results = new List<AnimeDiscoverItem>();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
            req.Headers.Add("X-Api-Key", config.SeerrApiKey);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return results;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<SeerrSearchResponse>(json);
            if (parsed?.Results == null)
            {
                return results;
            }

            foreach (var r in parsed.Results)
            {
                var itemType = r.MediaType ?? defaultMediaType ?? "tv";
                if (!string.Equals(itemType, "tv", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(itemType, "movie", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var title = r.Name ?? r.OriginalName ?? r.Title ?? r.OriginalTitle ?? "Unknown";
                var poster = string.IsNullOrWhiteSpace(r.PosterPath)
                    ? null
                    : $"https://image.tmdb.org/t/p/w500{r.PosterPath}";
                int? year = null;
                var dateStr = r.FirstAirDate ?? r.ReleaseDate;
                if (!string.IsNullOrWhiteSpace(dateStr) && dateStr.Length >= 4 && int.TryParse(dateStr[..4], out var y))
                {
                    year = y;
                }

                var alreadyInSeerr = r.MediaInfo != null && r.MediaInfo.Status >= 2;
                results.Add(new AnimeDiscoverItem(
                    r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    title,
                    r.Overview,
                    poster,
                    r.VoteAverage,
                    year,
                    "seerr",
                    ToSlug(title),
                    itemType.ToLowerInvariant(),
                    r.VoteCount,
                    r.OriginalLanguage,
                    r.GenreIds,
                    alreadyInSeerr));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Seerr discovery query failed for {Endpoint}", endpoint);
        }

        return results;
    }

    private async Task<List<AnimeDiscoverItem>> QueryJikanAsync(string? query, CancellationToken cancellationToken)
    {
        var results = new List<AnimeDiscoverItem>();
        try
        {
            var url = string.IsNullOrWhiteSpace(query)
                ? "https://api.jikan.moe/v4/top/anime?filter=airing&limit=20"
                : $"https://api.jikan.moe/v4/anime?q={Uri.EscapeDataString(query)}&limit=20";

            using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return results;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<JikanSearchResponse>(json);
            if (parsed?.Data == null)
            {
                return results;
            }

            foreach (var d in parsed.Data)
            {
                var title = d.TitleEnglish ?? d.Title ?? "Unknown";
                results.Add(new AnimeDiscoverItem(
                    d.MalId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    title,
                    d.Synopsis,
                    d.Images?.Jpg?.ImageUrl,
                    d.Score,
                    d.Year,
                    "jikan",
                    ToSlug(title)));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Jikan discovery query failed");
        }

        return results;
    }

    internal static string ToSlug(string title)
    {
        var sb = new StringBuilder(title.Length);
        var lastDash = false;
        foreach (var ch in title.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        return sb.ToString().TrimEnd('-');
    }

    private sealed class SeerrSearchResponse
    {
        [JsonPropertyName("results")] public List<SeerrResult>? Results { get; set; }
    }

    private sealed class SeerrResult
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("mediaType")] public string? MediaType { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("originalName")] public string? OriginalName { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("originalTitle")] public string? OriginalTitle { get; set; }
        [JsonPropertyName("overview")] public string? Overview { get; set; }
        [JsonPropertyName("posterPath")] public string? PosterPath { get; set; }
        [JsonPropertyName("voteAverage")] public double? VoteAverage { get; set; }
        [JsonPropertyName("voteCount")] public int? VoteCount { get; set; }
        [JsonPropertyName("originalLanguage")] public string? OriginalLanguage { get; set; }
        [JsonPropertyName("genreIds")] public List<int>? GenreIds { get; set; }
        [JsonPropertyName("mediaInfo")] public SeerrMediaInfo? MediaInfo { get; set; }
        [JsonPropertyName("firstAirDate")] public string? FirstAirDate { get; set; }
        [JsonPropertyName("releaseDate")] public string? ReleaseDate { get; set; }
    }

    private sealed class SeerrMediaInfo
    {
        [JsonPropertyName("status")] public int Status { get; set; }
    }

    private sealed class JikanSearchResponse
    {
        [JsonPropertyName("data")] public List<JikanAnime>? Data { get; set; }
    }

    private sealed class JikanAnime
    {
        [JsonPropertyName("mal_id")] public int MalId { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("title_english")] public string? TitleEnglish { get; set; }
        [JsonPropertyName("synopsis")] public string? Synopsis { get; set; }
        [JsonPropertyName("score")] public double? Score { get; set; }
        [JsonPropertyName("year")] public int? Year { get; set; }
        [JsonPropertyName("images")] public JikanImages? Images { get; set; }
    }

    private sealed class JikanImages
    {
        [JsonPropertyName("jpg")] public JikanJpg? Jpg { get; set; }
    }

    private sealed class JikanJpg
    {
        [JsonPropertyName("image_url")] public string? ImageUrl { get; set; }
    }

    private async Task<(int ServerId, int ProfileId, string? RootFolder)?> TryResolveAnimeMovieRoutingAsync(
        string baseUrl,
        string apiKey,
        int tmdbId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var movieReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/movie/{tmdbId}");
            movieReq.Headers.Add("X-Api-Key", apiKey);
            using var movieResp = await _httpClient.SendAsync(movieReq, cancellationToken).ConfigureAwait(false);
            if (!movieResp.IsSuccessStatusCode)
            {
                return null;
            }

            using var movieDoc = JsonDocument.Parse(await movieResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = movieDoc.RootElement;
            var isAnimation = root.TryGetProperty("genres", out var genres) &&
                              genres.ValueKind == JsonValueKind.Array &&
                              genres.EnumerateArray().Any(g => g.TryGetProperty("id", out var gid) && gid.TryGetInt32(out var idVal) && idVal == 16);
            var origLang = root.TryGetProperty("originalLanguage", out var langEl) ? langEl.GetString() : null;
            var hasAnimeKeyword = root.TryGetProperty("keywords", out var kwEl) &&
                                  kwEl.ValueKind == JsonValueKind.Array &&
                                  kwEl.EnumerateArray().Any(k => k.TryGetProperty("name", out var kn) &&
                                      string.Equals(kn.GetString(), "anime", StringComparison.OrdinalIgnoreCase));

            if (!isAnimation || (!string.Equals(origLang, "ja", StringComparison.OrdinalIgnoreCase) && !hasAnimeKeyword))
            {
                return null;
            }

            using var radarrReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/settings/radarr");
            radarrReq.Headers.Add("X-Api-Key", apiKey);
            using var radarrResp = await _httpClient.SendAsync(radarrReq, cancellationToken).ConfigureAwait(false);
            if (!radarrResp.IsSuccessStatusCode)
            {
                return null;
            }

            using var radarrDoc = JsonDocument.Parse(await radarrResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (radarrDoc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            JsonElement? selected = null;
            foreach (var srv in radarrDoc.RootElement.EnumerateArray())
            {
                var isDefault = srv.TryGetProperty("isDefault", out var dEl) && dEl.ValueKind == JsonValueKind.True;
                var is4k = srv.TryGetProperty("is4k", out var fEl) && fEl.ValueKind == JsonValueKind.True;
                if (isDefault && !is4k)
                {
                    selected = srv;
                    break;
                }

                selected ??= is4k ? null : srv;
            }

            if (selected is not { } radarr)
            {
                return null;
            }

            var serverId = radarr.TryGetProperty("id", out var sidEl) && sidEl.TryGetInt32(out var sid) ? sid : 0;
            var animeProfileId = radarr.TryGetProperty("activeAnimeProfileId", out var apEl) && apEl.TryGetInt32(out var apId) ? apId : 0;
            var animeDir = radarr.TryGetProperty("activeAnimeDirectory", out var adEl) ? adEl.GetString() : null;
            if (animeProfileId <= 0)
            {
                return null;
            }

            return (serverId, animeProfileId, animeDir);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve Seerr Radarr anime profile for TMDB {TmdbId}", tmdbId);
            return null;
        }
    }
}
