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
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration.SubscriptionSettings;
using Jellyfin.Plugin.StreamHub.Providers.Movies;
using MediathekView.Api.External;
using MediathekView.Api.Models;
using MediathekView.Api.Models.Enums;
using Microsoft.Extensions.Logging;
using PluginConfiguration = Jellyfin.Plugin.StreamHub.Configuration.PluginConfiguration;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Status of a user-submitted StreamHub media request across any supported provider.
/// </summary>
public sealed record StreamRequestRecord(
    string RequestId,
    string Title,
    string Slug,
    string RequestedBy,
    string Status,
    string Message,
    DateTime CreatedUtc,
    int EpisodesSynced);

/// <summary>
/// Unified request handler across all StreamHub providers (Fan-Edits, Consumet Anime, Mediathek, Movies &amp; TV):
/// subscribes &amp; syncs .strm/.nfo entries and notifies Seerr on fulfillment.
/// </summary>
public class StreamRequestService
{
    private static readonly SemaphoreSlim ConfigGate = new(1, 1);
    private readonly IAnimeSyncService _syncService;
    private readonly SeerrBridgeService _seerrBridge;
    private readonly ILogger<StreamRequestService> _logger;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IMediathekViewApiClient? _mediathekClient;
    private readonly MovieTvConsumetClient? _movieTvClient;
    private readonly ConcurrentDictionary<string, StreamRequestRecord> _requests = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamRequestService"/> class.
    /// </summary>
    public StreamRequestService(
        IAnimeSyncService syncService,
        SeerrBridgeService seerrBridge,
        ILogger<StreamRequestService> logger,
        IHttpClientFactory? httpClientFactory = null,
        IMediathekViewApiClient? mediathekClient = null,
        MovieTvConsumetClient? movieTvClient = null)
    {
        _syncService = syncService;
        _seerrBridge = seerrBridge;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _mediathekClient = mediathekClient;
        _movieTvClient = movieTvClient;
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

            var list = JsonSerializer.Deserialize<List<StreamRequestRecord>>(System.IO.File.ReadAllText(path));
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
            _logger.LogDebug(ex, "Could not load persisted pending stream requests");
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
            _logger.LogDebug(ex, "Could not persist pending stream requests");
        }
    }

    /// <summary>
    /// Remembers an upcoming/unreleased request so StreamHub will automatically fulfill it once episodes appear.
    /// </summary>
    public StreamRequestRecord RememberUpcomingRequest(string title, int? tmdbId, string requestedBy = "Seerr/Arr")
    {
        var slug = SeerrBridgeService.ToSlug(title);
        var existing = _requests.Values.FirstOrDefault(r =>
            (string.Equals(r.Title, title, StringComparison.OrdinalIgnoreCase) || string.Equals(r.Slug, slug, StringComparison.OrdinalIgnoreCase))
            && (string.Equals(r.Status, "PendingRelease", StringComparison.OrdinalIgnoreCase) || string.Equals(r.Status, "Pending", StringComparison.OrdinalIgnoreCase)));
        if (existing != null)
        {
            return existing;
        }

        var reqId = Guid.NewGuid().ToString("N")[..12];
        var rec = new StreamRequestRecord(
            reqId,
            title,
            slug,
            requestedBy,
            "PendingRelease",
            $"Queued '{title}' for upcoming release; StreamHub will auto-fulfill when episodes appear.",
            DateTime.UtcNow,
            0);
        _requests[reqId] = rec;
        PersistPendingRequests();
        _logger.LogInformation("Remembered upcoming stream request {Id} ({Title}, tmdb={TmdbId})", reqId, title, tmdbId);
        return rec;
    }

    /// <summary>
    /// Polls Seerr for pending requests that can be rescued by StreamHub
    /// and retries any PendingRelease requests against Consumet.
    /// </summary>
    public async Task<int> SyncPendingRequestsAndRescueSeerrAsync(CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var fulfilled = 0;

        var pending = _requests.Values
            .Where(r => string.Equals(r.Status, "PendingRelease", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(r.Status, "Pending", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var rec in pending)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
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

                var prevSlug = Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value;
                try
                {
                    Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = string.Join(",", slugs);
                    var syncRes = await _syncService.SyncAllAsync("consumet", cancellationToken).ConfigureAwait(false);
                    if (syncRes.TotalEpisodesSynced > 0)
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
                    Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = prevSlug;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Pending request re-check failed for {Title}", rec.Title);
            }
        }

        if (!string.IsNullOrWhiteSpace(config.SeerrUrl) && !string.IsNullOrWhiteSpace(config.SeerrApiKey) && _httpClientFactory != null)
        {
            try
            {
                fulfilled += await RescuePendingSeerrRequestsAsync(config, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Seerr pending-request rescue check failed");
            }
        }

        PersistPendingRequests();
        return fulfilled;
    }

    private async Task<int> RescuePendingSeerrRequestsAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var baseUrl = config.SeerrUrl.TrimEnd('/');
        var client = _httpClientFactory!.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/request?take=25&filter=pending");
        req.Headers.Add("X-Api-Key", config.SeerrApiKey);
        using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return 0;
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        var rescued = 0;
        foreach (var item in results.EnumerateArray())
        {
            if (!item.TryGetProperty("media", out var media))
            {
                continue;
            }

            var tmdbId = media.TryGetProperty("tmdbId", out var tIdEl) && tIdEl.TryGetInt32(out var tid) ? tid : (int?)null;
            var mediaType = media.TryGetProperty("mediaType", out var mtEl) ? mtEl.GetString() : "tv";
            if (!tmdbId.HasValue)
            {
                continue;
            }

            using var detailReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/{(mediaType == "movie" ? "movie" : "tv")}/{tmdbId.Value}");
            detailReq.Headers.Add("X-Api-Key", config.SeerrApiKey);
            using var detailResp = await client.SendAsync(detailReq, cancellationToken).ConfigureAwait(false);
            if (!detailResp.IsSuccessStatusCode)
            {
                continue;
            }

            var detailJson = await detailResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var dDoc = JsonDocument.Parse(detailJson);
            var isAnimation = dDoc.RootElement.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array &&
                              genres.EnumerateArray().Any(g => g.TryGetProperty("id", out var gid) && gid.TryGetInt32(out var idVal) && idVal == 16);
            var title = (dDoc.RootElement.TryGetProperty("name", out var nEl) ? nEl.GetString() : null)
                     ?? (dDoc.RootElement.TryGetProperty("title", out var tEl) ? tEl.GetString() : null);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var isGermanOrigin = dDoc.RootElement.TryGetProperty("originCountry", out var oc) && oc.ValueKind == JsonValueKind.Array &&
                                 oc.EnumerateArray().Any(c => string.Equals(c.GetString(), "DE", StringComparison.OrdinalIgnoreCase));
            var hintProvider = !isAnimation && isGermanOrigin && config.Mediathek.EnableMediathek
                ? "mediathek"
                : (!isAnimation && (config.EnableMoviesProvider || config.EnableTvProvider) ? "moviestv" : null);

            if (!isAnimation && hintProvider == null)
            {
                continue;
            }

            var alreadyPending = _requests.Values.Any(r => string.Equals(r.Title, title, StringComparison.OrdinalIgnoreCase));
            if (!alreadyPending)
            {
                await SubmitRequestAsync(title, null, tmdbId, "Seerr-Rescue", hintProvider, mediaType, cancellationToken).ConfigureAwait(false);
                rescued++;
            }
        }

        return rescued;
    }

    /// <summary>
    /// Gets all recorded user requests sorted newest-first.
    /// </summary>
    public IReadOnlyList<StreamRequestRecord> GetRequests() =>
        _requests.Values.OrderByDescending(r => r.CreatedUtc).ToList();

    /// <summary>
    /// Submits and auto-fulfills a media request via enabled StreamHub providers.
    /// </summary>
    public Task<StreamRequestRecord> SubmitRequestAsync(
        string title,
        string? slug,
        int? tmdbId,
        string requestedBy,
        CancellationToken cancellationToken = default) =>
        SubmitRequestAsync(title, slug, tmdbId, requestedBy, null, null, cancellationToken);

    /// <summary>
    /// Submits and auto-fulfills a media request across Fan-Edits, Consumet, Mediathek, or Movies &amp; TV.
    /// </summary>
    public async Task<StreamRequestRecord> SubmitRequestAsync(
        string title,
        string? slug,
        int? tmdbId,
        string requestedBy,
        string? preferredProvider,
        string? mediaType,
        CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var effectiveSlug = string.IsNullOrWhiteSpace(slug) ? SeerrBridgeService.ToSlug(title) : slug.Trim();
        var reqId = Guid.NewGuid().ToString("N")[..12];
        var resolvedSlugs = new List<string> { effectiveSlug };

        var matchedProvider = await ResolveAndSubscribeProviderAsync(title, preferredProvider, config, resolvedSlugs, cancellationToken).ConfigureAwait(false);
        effectiveSlug = resolvedSlugs[0];

        var user = string.IsNullOrWhiteSpace(requestedBy) ? "Jellyfin User" : requestedBy;
        var initialRecord = new StreamRequestRecord(
            reqId,
            title,
            effectiveSlug,
            user,
            "Syncing",
            $"Queued {effectiveSlug} on {matchedProvider}; syncing in background.",
            DateTime.UtcNow,
            0);
        _requests[reqId] = initialRecord;
        _logger.LogInformation("Stream request {Id} ({Title}) queued on {Provider} for {User}", reqId, title, matchedProvider, user);

        _ = Task.Run(async () =>
        {
            var prevSlug = Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value;
            try
            {
                if (string.Equals(matchedProvider, "consumet", StringComparison.OrdinalIgnoreCase))
                {
                    Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = string.Join(",", resolvedSlugs);
                }

                var syncResult = await _syncService.SyncAllAsync(matchedProvider, CancellationToken.None).ConfigureAwait(false);
                var totalEpisodes = syncResult.TotalEpisodesSynced;
                var status = syncResult.Success && totalEpisodes > 0 ? "Available" : "PendingRelease";
                var msg = totalEpisodes > 0
                    ? $"Synced {totalEpisodes} episodes across {resolvedSlugs.Count} entries via {matchedProvider}."
                    : $"Remembered {string.Join(", ", resolvedSlugs)} for upcoming release on {matchedProvider} ({syncResult.Message}).";

                if (status == "Available")
                {
                    await _seerrBridge.NotifyFulfilledAsync(title, tmdbId, user, config, CancellationToken.None).ConfigureAwait(false);
                }

                _requests[reqId] = initialRecord with { Status = status, Message = msg, EpisodesSynced = totalEpisodes };
                PersistPendingRequests();
                _logger.LogInformation("Stream request {Id} ({Title}) -> {Status}: {Msg}", reqId, title, status, msg);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background fulfillment failed for stream request {Id} ({Title})", reqId, title);
                _requests[reqId] = initialRecord with { Status = "Pending", Message = $"Sync error on {matchedProvider}: {ex.Message}" };
            }
            finally
            {
                Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = prevSlug;
            }
        });

        await Task.CompletedTask.ConfigureAwait(false);
        return initialRecord;
    }

    private async Task<string> ResolveAndSubscribeProviderAsync(
        string title,
        string? preferredProvider,
        PluginConfiguration config,
        List<string> resolvedSlugs,
        CancellationToken cancellationToken)
    {
        if (string.Equals(preferredProvider, "mediathek", StringComparison.OrdinalIgnoreCase))
        {
            await SubscribeMediathekAsync(title, config, cancellationToken).ConfigureAwait(false);
            return "mediathek";
        }

        if (string.Equals(preferredProvider, "moviestv", StringComparison.OrdinalIgnoreCase))
        {
            return "moviestv";
        }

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
                resolvedSlugs.Clear();
                resolvedSlugs.AddRange(franchiseSlugs);
            }
            else if (config.Mediathek.EnableMediathek && await HasMediathekMatchAsync(title, cancellationToken).ConfigureAwait(false))
            {
                await SubscribeMediathekAsync(title, config, cancellationToken).ConfigureAwait(false);
                return "mediathek";
            }
            else if ((config.EnableMoviesProvider || config.EnableTvProvider) && _movieTvClient != null)
            {
                var mt = await _movieTvClient.SearchAsync(config, title, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (mt.Count > 0)
                {
                    return "moviestv";
                }
            }
        }

        await ConfigGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string matchedProvider;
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
            return matchedProvider;
        }
        finally
        {
            ConfigGate.Release();
        }
    }

    private async Task<bool> HasMediathekMatchAsync(string title, CancellationToken cancellationToken)
    {
        if (_mediathekClient == null)
        {
            return false;
        }

        try
        {
            var medQuery = new ApiQueryDto
            {
                Queries = new System.Collections.ObjectModel.Collection<QueryFieldsDto>
                {
                    new() { Fields = new System.Collections.ObjectModel.Collection<QueryFieldType> { QueryFieldType.Topic, QueryFieldType.Title }, Query = title }
                },
                Size = 3
            };
            var res = await _mediathekClient.SearchAsync(medQuery, cancellationToken).ConfigureAwait(false);
            return res?.Results?.Count > 0;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Mediathek lookup failed for request '{Title}'", title);
            return false;
        }
    }

    private async Task SubscribeMediathekAsync(string title, PluginConfiguration config, CancellationToken cancellationToken)
    {
        await ConfigGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            config.Mediathek.EnableMediathek = true;
            if (!config.Mediathek.Subscriptions.Any(s => string.Equals(s.Name, title, StringComparison.OrdinalIgnoreCase)))
            {
                var useStrm = string.Equals(config.Mediathek.MediathekSyncMode, "Stream", StringComparison.OrdinalIgnoreCase)
                    || config.Mediathek.SubscriptionDefaults.DownloadSettings.UseStreamingUrlFiles;
                config.Mediathek.Subscriptions.Add(new Subscription
                {
                    Name = title,
                    IsEnabled = true,
                    Search = new SearchSettings
                    {
                        Criteria = new System.Collections.ObjectModel.Collection<QueryFieldsDto>
                        {
                            new() { Query = title, Fields = new System.Collections.ObjectModel.Collection<QueryFieldType> { QueryFieldType.Topic } }
                        }
                    },
                    Download = new DownloadSettings { UseStreamingUrlFiles = useStrm }
                });
            }

            Plugin.Instance?.SaveConfiguration();
        }
        finally
        {
            ConfigGate.Release();
        }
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
                if (!Regex.IsMatch(normRes, $@"(?:^|\s){Regex.Escape(normBase)}(?:\s|$)") ||
                    normRes.Contains("official pv", StringComparison.Ordinal) ||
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
