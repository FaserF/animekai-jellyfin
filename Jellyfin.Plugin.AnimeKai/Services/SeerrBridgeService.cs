using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services;

/// <summary>
/// Anime discovery item returned by Seerr or Jikan fallback.
/// </summary>
public sealed record AnimeDiscoverItem(
    string Id,
    string Title,
    string? Overview,
    string? PosterUrl,
    double? Rating,
    int? Year,
    string Source,
    string? Slug);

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
        var results = new List<AnimeDiscoverItem>();
        try
        {
            var baseUrl = config.SeerrUrl.TrimEnd('/');
            var endpoint = string.IsNullOrWhiteSpace(query)
                ? $"{baseUrl}/api/v1/discover/tv?genre=16&sortBy=popularity.desc"
                : $"{baseUrl}/api/v1/search?query={Uri.EscapeDataString(query)}";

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
                if (r.MediaType != null &&
                    !string.Equals(r.MediaType, "tv", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(r.MediaType, "movie", StringComparison.OrdinalIgnoreCase))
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

                results.Add(new AnimeDiscoverItem(
                    r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    title,
                    r.Overview,
                    poster,
                    r.VoteAverage,
                    year,
                    "seerr",
                    ToSlug(title)));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Seerr discovery query failed; falling back to Jikan");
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
        [JsonPropertyName("firstAirDate")] public string? FirstAirDate { get; set; }
        [JsonPropertyName("releaseDate")] public string? ReleaseDate { get; set; }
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
}
