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

                var status = anySuccess && totalEpisodes > 0 ? "Available" : "Pending";
                var msg = totalEpisodes > 0
                    ? $"Synced {totalEpisodes} episodes across {resolvedSlugs.Count} franchise entries via {matchedProvider}."
                    : $"Queued {string.Join(", ", resolvedSlugs)} on {matchedProvider} ({lastMsg}).";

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
