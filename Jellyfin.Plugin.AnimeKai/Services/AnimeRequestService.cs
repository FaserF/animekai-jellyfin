using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services;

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
    private readonly ConcurrentDictionary<string, AnimeRequestRecord> _requests = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeRequestService"/> class.
    /// </summary>
    public AnimeRequestService(
        IAnimeSyncService syncService,
        SeerrBridgeService seerrBridge,
        ILogger<AnimeRequestService> logger)
    {
        _syncService = syncService;
        _seerrBridge = seerrBridge;
        _logger = logger;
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

        // Check if it matches a built-in fan-edit provider first
        string? matchedProvider = null;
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
            else if (title.Contains("Re:Zero", StringComparison.OrdinalIgnoreCase) || title.Contains("Re: Zero", StringComparison.OrdinalIgnoreCase))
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
                if (!existing.Contains(effectiveSlug, StringComparer.OrdinalIgnoreCase))
                {
                    existing.Add(effectiveSlug);
                    config.ConsumetSubscribedShows = string.Join(",", existing);
                }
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
            var prevSlug = Jellyfin.Plugin.AnimeKai.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value;
            try
            {
                if (string.Equals(matchedProvider, "consumet", StringComparison.OrdinalIgnoreCase))
                {
                    Jellyfin.Plugin.AnimeKai.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = effectiveSlug;
                }

                var syncResult = await _syncService.SyncAllAsync(matchedProvider, CancellationToken.None).ConfigureAwait(false);
                var status = syncResult.Success && syncResult.TotalEpisodesSynced > 0 ? "Available" : "Pending";
                var msg = syncResult.TotalEpisodesSynced > 0
                    ? $"Synced {syncResult.TotalEpisodesSynced} episodes via {matchedProvider}."
                    : $"Queued {effectiveSlug} on {matchedProvider} ({syncResult.Message}).";

                if (status == "Available")
                {
                    await _seerrBridge.NotifyFulfilledAsync(title, tmdbId, user, config, CancellationToken.None).ConfigureAwait(false);
                }

                _requests[reqId] = initialRecord with
                {
                    Status = status,
                    Message = msg,
                    EpisodesSynced = syncResult.TotalEpisodesSynced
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
                Jellyfin.Plugin.AnimeKai.Providers.Consumet.ConsumetStreamProvider.RequestedSlugContext.Value = prevSlug;
            }
        });

        await Task.CompletedTask.ConfigureAwait(false);
        return initialRecord;
    }
}
