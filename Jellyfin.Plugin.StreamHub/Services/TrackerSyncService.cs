using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Bidirectional tracker synchronization for AniList, MyAnimeList, and Simkl.
/// Strictly opt-in via EnableTrackerSync (default false).
/// </summary>
public class TrackerSyncService : IHostedService
{
    private readonly ISessionManager _sessionManager;
    private readonly HttpClient _httpClient;
    private readonly ILogger<TrackerSyncService> _logger;

    public TrackerSyncService(
        ISessionManager sessionManager,
        HttpClient httpClient,
        ILogger<TrackerSyncService> logger)
    {
        _sessionManager = sessionManager;
        _httpClient = httpClient;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        return Task.CompletedTask;
    }

    private async void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.EnableTrackerSync || !e.PlayedToCompletion)
        {
            return;
        }

        if (e.Item is not Episode ep || string.IsNullOrWhiteSpace(ep.SeriesName) || !ep.IndexNumber.HasValue)
        {
            return;
        }

        try
        {
            await ScrobbleEpisodeAsync(cfg, ep.SeriesName, ep.IndexNumber.Value, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tracker scrobble failed for {Series} Ep {Ep}", ep.SeriesName, ep.IndexNumber);
        }
    }

    public async Task ScrobbleEpisodeAsync(PluginConfiguration cfg, string seriesTitle, int episodeNumber, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(cfg.AniListAccessToken))
        {
            await ScrobbleAniListAsync(cfg.AniListAccessToken, seriesTitle, episodeNumber, ct).ConfigureAwait(false);
        }
        if (!string.IsNullOrWhiteSpace(cfg.MyAnimeListAccessToken))
        {
            await ScrobbleMalAsync(cfg.MyAnimeListAccessToken, seriesTitle, episodeNumber, ct).ConfigureAwait(false);
        }
        if (!string.IsNullOrWhiteSpace(cfg.SimklAccessToken) && !string.IsNullOrWhiteSpace(cfg.SimklClientId))
        {
            await ScrobbleSimklAsync(cfg.SimklAccessToken, cfg.SimklClientId, seriesTitle, episodeNumber, ct).ConfigureAwait(false);
        }
    }

    private async Task ScrobbleAniListAsync(string token, string title, int episodeNumber, CancellationToken ct)
    {
        const string searchQuery = "query ($search: String) { Media(search: $search, type: ANIME) { id } }";
        var searchPayload = JsonSerializer.Serialize(new { query = searchQuery, variables = new { search = title } });
        using var searchReq = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co")
        {
            Content = new StringContent(searchPayload, Encoding.UTF8, "application/json")
        };
        searchReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var searchResp = await _httpClient.SendAsync(searchReq, ct).ConfigureAwait(false);
        if (!searchResp.IsSuccessStatusCode) return;

        using var doc = await JsonDocument.ParseAsync(await searchResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("Media", out var media)
            || media.ValueKind != JsonValueKind.Object
            || !media.TryGetProperty("id", out var idEl))
        {
            return;
        }

        var mediaId = idEl.GetInt32();
        const string mutateQuery = "mutation ($mediaId: Int, $progress: Int) { SaveMediaListEntry(mediaId: $mediaId, progress: $progress, status: CURRENT) { id progress } }";
        var mutatePayload = JsonSerializer.Serialize(new { query = mutateQuery, variables = new { mediaId, progress = episodeNumber } });
        using var mutReq = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co")
        {
            Content = new StringContent(mutatePayload, Encoding.UTF8, "application/json")
        };
        mutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var mutResp = await _httpClient.SendAsync(mutReq, ct).ConfigureAwait(false);
        _logger.LogInformation("AniList scrobble {Title} Ep {Ep}: {Status}", title, episodeNumber, mutResp.StatusCode);
    }

    private async Task ScrobbleMalAsync(string token, string title, int episodeNumber, CancellationToken ct)
    {
        using var searchReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.myanimelist.net/v2/anime?q={Uri.EscapeDataString(title)}&limit=1");
        searchReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var searchResp = await _httpClient.SendAsync(searchReq, ct).ConfigureAwait(false);
        if (!searchResp.IsSuccessStatusCode) return;

        using var doc = await JsonDocument.ParseAsync(await searchResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        var first = doc.RootElement.GetProperty("data").EnumerateArray().FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object) return;
        var animeId = first.GetProperty("node").GetProperty("id").GetInt32();

        using var updateReq = new HttpRequestMessage(HttpMethod.Patch, $"https://api.myanimelist.net/v2/anime/{animeId}/my_list_status")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["status"] = "watching",
                ["num_watched_episodes"] = episodeNumber.ToString()
            })
        };
        updateReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var updateResp = await _httpClient.SendAsync(updateReq, ct).ConfigureAwait(false);
        _logger.LogInformation("MAL scrobble {Title} Ep {Ep}: {Status}", title, episodeNumber, updateResp.StatusCode);
    }

    private async Task ScrobbleSimklAsync(string token, string clientId, string title, int episodeNumber, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            shows = new[]
            {
                new { title, episodes = new[] { new { number = episodeNumber } } }
            }
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.simkl.com/sync/history")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("simkl-api-key", clientId);
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        _logger.LogInformation("Simkl scrobble {Title} Ep {Ep}: {Status}", title, episodeNumber, resp.StatusCode);
    }

    public async Task<List<string>> FetchAniListWatchlistTitlesAsync(string token, CancellationToken ct)
    {
        var titles = new List<string>();
        if (string.IsNullOrWhiteSpace(token)) return titles;

        const string viewerQuery = "query { Viewer { id } }";
        using var vReq = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query = viewerQuery }), Encoding.UTF8, "application/json")
        };
        vReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var vResp = await _httpClient.SendAsync(vReq, ct).ConfigureAwait(false);
        if (!vResp.IsSuccessStatusCode) return titles;

        using var vDoc = await JsonDocument.ParseAsync(await vResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        var userId = vDoc.RootElement.GetProperty("data").GetProperty("Viewer").GetProperty("id").GetInt32();

        const string listQuery = "query ($userId: Int) { MediaListCollection(userId: $userId, type: ANIME, status_in: [CURRENT, PLANNING]) { lists { entries { media { title { romaji english } } } } } }";
        var listPayload = JsonSerializer.Serialize(new { query = listQuery, variables = new { userId } });
        using var lReq = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co")
        {
            Content = new StringContent(listPayload, Encoding.UTF8, "application/json")
        };
        lReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var lResp = await _httpClient.SendAsync(lReq, ct).ConfigureAwait(false);
        if (!lResp.IsSuccessStatusCode) return titles;

        using var lDoc = await JsonDocument.ParseAsync(await lResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        foreach (var list in lDoc.RootElement.GetProperty("data").GetProperty("MediaListCollection").GetProperty("lists").EnumerateArray())
        {
            foreach (var entry in list.GetProperty("entries").EnumerateArray())
            {
                var t = entry.GetProperty("media").GetProperty("title");
                var name = t.TryGetProperty("english", out var en) && en.ValueKind == JsonValueKind.String
                    ? en.GetString()
                    : t.GetProperty("romaji").GetString();
                if (!string.IsNullOrWhiteSpace(name)) titles.Add(name!);
            }
        }
        return titles;
    }
}
