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

        var syncResult = await _syncService.SyncAllAsync(matchedProvider, cancellationToken).ConfigureAwait(false);
        var status = syncResult.Success && syncResult.TotalEpisodesSynced > 0 ? "Available" : "Pending";
        var msg = syncResult.TotalEpisodesSynced > 0
            ? $"Synced {syncResult.TotalEpisodesSynced} episodes via {matchedProvider}."
            : $"Queued {effectiveSlug} on {matchedProvider} ({syncResult.Message}).";

        if (status == "Available")
        {
            await _seerrBridge.NotifyFulfilledAsync(title, tmdbId, requestedBy, config, cancellationToken).ConfigureAwait(false);
        }

        var record = new AnimeRequestRecord(
            reqId,
            title,
            effectiveSlug,
            string.IsNullOrWhiteSpace(requestedBy) ? "Jellyfin User" : requestedBy,
            status,
            msg,
            DateTime.UtcNow,
            syncResult.TotalEpisodesSynced);

        _requests[reqId] = record;
        _logger.LogInformation("Anime request {Id} ({Title}) -> {Status}: {Msg}", reqId, title, status, msg);
        return record;
    }
}
