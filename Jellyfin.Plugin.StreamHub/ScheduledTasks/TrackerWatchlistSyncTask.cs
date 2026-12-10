using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Providers.CloudStream;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.ScheduledTasks;

/// <summary>
/// Imports AniList Watching/Planning entries into ConsumetSubscribedShows when EnableTrackerSync &amp; TrackerAutoSubscribe are enabled.
/// </summary>
public class TrackerWatchlistSyncTask : IScheduledTask
{
    private readonly Services.TrackerSyncService _trackerService;
    private readonly CloudStreamGatewayClient _gateway;
    private readonly ILogger<TrackerWatchlistSyncTask> _logger;

    public TrackerWatchlistSyncTask(
        Services.TrackerSyncService trackerService,
        CloudStreamGatewayClient gateway,
        ILogger<TrackerWatchlistSyncTask> logger)
    {
        _trackerService = trackerService;
        _gateway = gateway;
        _logger = logger;
    }

    public string Name => "AnimeKai Tracker Watchlist Sync";
    public string Key => "AnimeKaiTrackerWatchlistSync";
    public string Description => "Imports AniList/MAL/Simkl watchlist titles into Consumet subscribed shows (opt-in).";
    public string Category => "StreamHub";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(12).Ticks }
    };

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.EnableTrackerSync || !cfg.TrackerAutoSubscribe)
        {
            progress.Report(100);
            return;
        }

        var titles = await _trackerService.FetchAniListWatchlistTitlesAsync(cfg.AniListAccessToken, cancellationToken).ConfigureAwait(false);
        if (titles.Count == 0)
        {
            progress.Report(100);
            return;
        }

        var existing = (cfg.ConsumetSubscribedShows ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = 0;
        for (var i = 0; i < titles.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = await _gateway.SearchAsync(titles[i], "anime", cancellationToken).ConfigureAwait(false);
            var slug = matches.FirstOrDefault()?.Id;
            if (!string.IsNullOrWhiteSpace(slug) && existing.Add(slug))
            {
                added++;
            }
            progress.Report((i + 1) * 100.0 / titles.Count);
        }

        if (added > 0)
        {
            cfg.ConsumetSubscribedShows = string.Join(", ", existing);
            Plugin.Instance?.SaveConfiguration();
            _logger.LogInformation("TrackerWatchlistSyncTask added {Count} new subscribed anime slugs", added);
        }
    }
}
