using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Status of a user-submitted anime request.
/// </summary>
public sealed record AnimeRequestRecord(
    string RequestId,
    string Title,
    string Slug,
    string RequestedBy,
    string Status,
    string Message,
    DateTime CreatedUtc,
    int EpisodesSynced);

/// <summary>
/// Handles user anime requests: checks fan-edits/Consumet, subscribes &amp; syncs .strm/.nfo, and notifies via Seerr.
/// </summary>
public class AnimeRequestService
{
    private static readonly SemaphoreSlim ConfigGate = new(1, 1);
    private readonly IAnimeSyncService _syncService;
    private readonly SeerrBridgeService _seerrBridge;
    private readonly ILogger<AnimeRequestService> _logger;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly ConcurrentDictionary<string, AnimeRequestRecord> _requests = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeRequestService"/> class.
    /// </summary>
    public AnimeRequestService(
        IAnimeSyncService syncService,
        SeerrBridgeService seerrBridge,
        ILogger<AnimeRequestService> logger,
        IHttpClientFactory? httpClientFactory = null)
    {
        _syncService = syncService;
        _seerrBridge = seerrBridge;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        LoadPersistedPendingRequests();
    }

    private string PendingStorePath
    {
        get
        {
            var dir = Plugin.Instance?.DataFolderPath;
            return string.IsNullOrWhiteSpace(dir)
                ? string.Empty
                : System.IO.Path.Combine(dir, "streamhub_pending_requests.json");
        }
    }

    private void LoadPersistedPendingRequests()
    {
        try
        {
            var path = PendingStorePath;
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
            {
                return;
            }

            var list = JsonSerializer.Deserialize<List<AnimeRequestRecord>>(System.IO.File.ReadAllText(path));
            if (list != null)
            {
                foreach (var r in list)
                {
                    _requests[r.RequestId] = r;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load persisted pending anime requests");
        }
    }

    private void PersistPendingRequests()
    {
        try
        {
            var path = PendingStorePath;
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var pending = _requests.Values
                .Where(r => string.Equals(r.Status, "Pending", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(r.Status, "PendingRelease", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(r.Status, "Syncing", StringComparison.OrdinalIgnoreCase))
                .ToList();
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(pending));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist pending anime requests");
        }
    }

    /// <summary>
    /// Remembers an upcoming/unreleased anime request so StreamHub will automatically fulfill it once episodes appear.
    /// </summary>
    public AnimeRequestRecord RememberUpcomingRequest(string title, int? tmdbId, string requestedBy = "Seerr/Arr")
    {
        var slug = SeerrBridgeService.ToSlug(title);
        var existing = _requests.Values.FirstOrDefault(r =>
            string.Equals(r.Title, title, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.Slug, slug, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            return existing;
        }

        var reqId = Guid.NewGuid().ToString("N")[..12];
        var rec = new AnimeRequestRecord(
            reqId,
            title.Trim(),
            slug,
            requestedBy,
            "PendingRelease",
            "Queued for upcoming release; will auto-provision when episodes become available.",
            DateTime.UtcNow,
            0);
        _requests[reqId] = rec;
        PersistPendingRequests();
        _logger.LogInformation("Remembered upcoming anime request {Id} ({Title}, TMDb={TmdbId}) from {User}", reqId, title, tmdbId, requestedBy);
        return rec;
    }

    /// <summary>
    /// Rescues failed/pending anime requests from Seerr (e.g. rejected by Sonarr before Skyhook indexing)
    /// and retries any PendingRelease requests against Consumet.
    /// </summary>
    public async Task<int> SyncPendingRequestsAndRescueSeerrAsync(CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        await RescueFailedSeerrRequestsAsync(config, cancellationToken).ConfigureAwait(false);

        var pending = _requests.Values
            .Where(r => string.Equals(r.Status, "PendingRelease", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(r.Status, "Pending", StringComparison.OrdinalIgnoreCase))
            .ToList();

        int fulfilled = 0;
        foreach (var rec in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slugs = await ResolveConsumetFranchiseSlugsAsync(rec.Title, config, cancellationToken).ConfigureAwait(false);
            if (slugs.Count == 0)
            {
                continue;
            }

            await ConfigGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                config.EnableConsumet = true;
                var existing = (config.ConsumetSubscribedShows ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                foreach (var s in slugs)
                {
                    if (!existing.Contains(s, StringComparer.OrdinalIgnoreCase))
                    {
                        existing.Add(s);
                    }
                }

                config.ConsumetSubscribedShows = string.Join(",", existing);
                Plugin.Instance?.SaveConfiguration();
            }
            finally
            {
                ConfigGate.Release();
            }

            var prevSlug = Jellyfin.Plugin.StreamHub.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value;
            try
            {
                Jellyfin.Plugin.StreamHub.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = string.Join(",", slugs);
                var syncRes = await _syncService.SyncAllAsync("consumet", cancellationToken).ConfigureAwait(false);
                if (syncRes.Success && syncRes.TotalEpisodesSynced > 0)
                {
                    _requests[rec.RequestId] = rec with
                    {
                        Status = "Available",
                        Message = $"Auto-fulfilled {syncRes.TotalEpisodesSynced} episodes via consumet.",
                        EpisodesSynced = syncRes.TotalEpisodesSynced
                    };
                    fulfilled++;
                }
            }
            finally
            {
                Jellyfin.Plugin.StreamHub.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = prevSlug;
            }
        }

        if (fulfilled > 0)
        {
            PersistPendingRequests();
        }

        return fulfilled;
    }

    private async Task RescueFailedSeerrRequestsAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        if (!config.EnableSeerrBridge || string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey) || _httpClientFactory == null)
        {
            return;
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            var baseUrl = config.SeerrUrl.TrimEnd('/');
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/request?take=50&filter=failed");
            req.Headers.Add("X-Api-Key", config.SeerrApiKey);
            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var r in results.EnumerateArray())
            {
                if (!r.TryGetProperty("media", out var media))
                {
                    continue;
                }

                var tmdbId = media.TryGetProperty("tmdbId", out var tid) && tid.ValueKind == JsonValueKind.Number ? tid.GetInt32() : 0;
                var mediaType = media.TryGetProperty("mediaType", out var mt) ? mt.GetString() ?? "tv" : "tv";
                if (tmdbId <= 0)
                {
                    continue;
                }

                using var detailReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/{(mediaType == "movie" ? "movie" : "tv")}/{tmdbId}");
                detailReq.Headers.Add("X-Api-Key", config.SeerrApiKey);
                using var detailResp = await client.SendAsync(detailReq, cancellationToken).ConfigureAwait(false);
                if (!detailResp.IsSuccessStatusCode)
                {
                    continue;
                }

                using var detailDoc = JsonDocument.Parse(await detailResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                var root = detailDoc.RootElement;
                var isAnime = root.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array &&
                              genres.EnumerateArray().Any(g => g.TryGetProperty("id", out var gid) && gid.ValueKind == JsonValueKind.Number && gid.GetInt32() == 16);
                if (!isAnime)
                {
                    continue;
                }

                var title = root.TryGetProperty("name", out var n) ? n.GetString() : (root.TryGetProperty("title", out var t) ? t.GetString() : null);
                if (!string.IsNullOrWhiteSpace(title))
                {
                    RememberUpcomingRequest(title, tmdbId, "Seerr (Rescued)");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Seerr failed-request rescue check failed");
        }
    }

    /// <summary>
    /// Returns all tracked requests ordered newest first.
    /// </summary>
    public IReadOnlyList<AnimeRequestRecord> GetRequests()
        => _requests.Values.OrderByDescending(r => r.CreatedUtc).ToList();

    /// <summary>
    /// Submits and auto-fulfills an anime request via enabled providers or Consumet subscription.
    /// </summary>
    public async Task<AnimeRequestRecord> SubmitRequestAsync(
        string title,
        string? slug,
        int? tmdbId,
        string requestedBy,
        CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var effectiveSlug = string.IsNullOrWhiteSpace(slug) ? SeerrBridgeService.ToSlug(title) : slug.Trim();
        var reqId = Guid.NewGuid().ToString("N")[..12];

        var resolvedSlugs = new List<string> { effectiveSlug };

        // Check if it matches a built-in fan-edit provider first
        string? matchedProvider = null;
        var isBuiltIn = title.Contains("One Piece", StringComparison.OrdinalIgnoreCase)
            || title.Contains("One Pace", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Naruto", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Bleach", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Perfect Run", StringComparison.OrdinalIgnoreCase);

        if (!isBuiltIn)
        {
            var franchiseSlugs = await ResolveConsumetFranchiseSlugsAsync(title, config, cancellationToken).ConfigureAwait(false);
            if (franchiseSlugs.Count > 0)
            {
                resolvedSlugs = franchiseSlugs;
                effectiveSlug = franchiseSlugs[0];
            }
        }

        await ConfigGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (title.Contains("One Piece", StringComparison.OrdinalIgnoreCase) || title.Contains("One Pace", StringComparison.OrdinalIgnoreCase))
            {
                matchedProvider = "onepace";
                config.EnableOnePace = true;
            }
            else if (title.Contains("Naruto", StringComparison.OrdinalIgnoreCase))
            {
                matchedProvider = "narutokai";
                config.EnableNarutoKai = true;
            }
            else if (title.Contains("Bleach", StringComparison.OrdinalIgnoreCase))
            {
                matchedProvider = "bleachkai";
                config.EnableBleachKai = true;
            }
            else if (title.Contains("Perfect Run", StringComparison.OrdinalIgnoreCase))
            {
                matchedProvider = "rezero";
                config.EnableRezero = true;
            }
            else
            {
                matchedProvider = "consumet";
                config.EnableConsumet = true;
                var existing = (config.ConsumetSubscribedShows ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                foreach (var s in resolvedSlugs)
                {
                    if (!existing.Contains(s, StringComparer.OrdinalIgnoreCase))
                    {
                        existing.Add(s);
                    }
                }

                config.ConsumetSubscribedShows = string.Join(",", existing);
            }

            Plugin.Instance?.SaveConfiguration();
        }
        finally
        {
            ConfigGate.Release();
        }

        var user = string.IsNullOrWhiteSpace(requestedBy) ? "Jellyfin User" : requestedBy;
        var initialRecord = new AnimeRequestRecord(
            reqId,
            title,
            effectiveSlug,
            user,
            "Syncing",
            $"Queued {effectiveSlug} on {matchedProvider}; syncing in background.",
            DateTime.UtcNow,
            0);
        _requests[reqId] = initialRecord;
        _logger.LogInformation("Anime request {Id} ({Title}) queued on {Provider} for {User}", reqId, title, matchedProvider, user);

        // Run sync in background with independent CancellationToken so HTTP client timeouts never cancel the sync
        _ = Task.Run(async () =>
        {
            var prevSlug = Jellyfin.Plugin.StreamHub.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value;
            try
            {
                if (string.Equals(matchedProvider, "consumet", StringComparison.OrdinalIgnoreCase))
                {
                    Jellyfin.Plugin.StreamHub.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = string.Join(",", resolvedSlugs);
                }

                var syncResult = await _syncService.SyncAllAsync(matchedProvider, CancellationToken.None).ConfigureAwait(false);
                var totalEpisodes = syncResult.TotalEpisodesSynced;
                var anySuccess = syncResult.Success;
                var lastMsg = syncResult.Message;

                var status = anySuccess && totalEpisodes > 0 ? "Available" : "PendingRelease";
                var msg = totalEpisodes > 0
                    ? $"Synced {totalEpisodes} episodes across {resolvedSlugs.Count} franchise entries via {matchedProvider}."
                    : $"Remembered {string.Join(", ", resolvedSlugs)} for upcoming release on {matchedProvider} ({lastMsg}).";

                if (status == "Available")
                {
                    await _seerrBridge.NotifyFulfilledAsync(title, tmdbId, user, config, CancellationToken.None).ConfigureAwait(false);
                }

                _requests[reqId] = initialRecord with
                {
                    Status = status,
                    Message = msg,
                    EpisodesSynced = totalEpisodes
                };
                PersistPendingRequests();
                _logger.LogInformation("Anime request {Id} ({Title}) -> {Status}: {Msg}", reqId, title, status, msg);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background fulfillment failed for anime request {Id} ({Title})", reqId, title);
                _requests[reqId] = initialRecord with
                {
                    Status = "Pending",
                    Message = $"Sync error on {matchedProvider}: {ex.Message}"
                };
            }
            finally
            {
                Jellyfin.Plugin.StreamHub.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = prevSlug;
            }
        });

        await Task.CompletedTask.ConfigureAwait(false);
        return initialRecord;
    }

    private async Task<List<string>> ResolveConsumetFranchiseSlugsAsync(
        string title,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var slugs = new List<string>();
        if (_httpClientFactory == null || string.IsNullOrWhiteSpace(config.ConsumetApiUrl) ||
            config.ConsumetApiUrl.Contains("api.consumet.org", StringComparison.OrdinalIgnoreCase))
        {
            return slugs;
        }

        var colonIdx = title.IndexOf(':');
        var baseQuery = (colonIdx > 2 ? title[..colonIdx] : title).Trim();
        baseQuery = Regex.Replace(baseQuery, @"\s+(?:Season\s+\d+|\d+(?:nd|rd|th)\s+Season|Part\s+\d+)\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();
        var normBase = Regex.Replace(baseQuery.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
        if (normBase.Length < 3)
        {
            return slugs;
        }

        try
        {
            var baseUrl = config.ConsumetApiUrl.TrimEnd('/') + "/";
            var provider = string.IsNullOrWhiteSpace(config.ConsumetProvider) ? "hianime" : config.ConsumetProvider.ToLowerInvariant();
            var url = $"{baseUrl}anime/{Uri.EscapeDataString(provider)}/search/{Uri.EscapeDataString(baseQuery)}";
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var resp = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return slugs;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return slugs;
            }

            var excludedTokens = (config.ConsumetExcludedShows ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var item in results.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var resTitle = item.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(resTitle))
                {
                    continue;
                }

                if (Regex.IsMatch(id, @"-(?=[0-9a-f]*\d)[0-9a-f]{5}(?:-\d+)?$", RegexOptions.IgnoreCase) ||
                    excludedTokens.Any(tok => id.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                                              resTitle.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var decodedTitle = System.Net.WebUtility.HtmlDecode(resTitle);
                var normRes = Regex.Replace(decodedTitle.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
                if (!Regex.IsMatch(normRes, $@"(?:^|\s){Regex.Escape(normBase)}(?:\s|$)"))
                {
                    continue;
                }

                if (normRes.Contains("official pv", StringComparison.Ordinal) ||
                    normRes.Contains("recap", StringComparison.Ordinal) ||
                    normRes.Contains("digest", StringComparison.Ordinal) ||
                    Regex.IsMatch(id, @"-\d+-\d+$"))
                {
                    continue;
                }

                if (!slugs.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    slugs.Add(id);
                }
            }

            _logger.LogInformation("Resolved {Count} Consumet franchise slugs for '{Title}': {Slugs}", slugs.Count, title, string.Join(", ", slugs));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Consumet franchise slug resolution failed for {Title}", title);
        }

        return slugs;
    }
}
