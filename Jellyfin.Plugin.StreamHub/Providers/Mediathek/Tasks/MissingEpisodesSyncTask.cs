using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek.Tasks;

/// <summary>
/// Scheduled task to scan existing series and sync missing episodes from ARD/ZDF Mediathek.
/// </summary>
public class MissingEpisodesSyncTask : IScheduledTask
{
    private readonly ILogger<MissingEpisodesSyncTask> _logger;
    private readonly IMissingEpisodeService _missingEpisodeService;

    /// <summary>
    /// Initializes a new instance of the <see cref="MissingEpisodesSyncTask"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="missingEpisodeService">The missing episode service.</param>
    public MissingEpisodesSyncTask(
        ILogger<MissingEpisodesSyncTask> logger,
        IMissingEpisodeService missingEpisodeService)
    {
        _logger = logger;
        _missingEpisodeService = missingEpisodeService;
    }

    /// <inheritdoc />
    public string Name => "Mediathek Missing Episodes Sync";

    /// <inheritdoc />
    public string Key => Constants.GetSchedTaskKey("MissingEpisodesSync");

    /// <inheritdoc />
    public string Category => Constants.SchedTaskCat;

    /// <inheritdoc />
    public string Description => "Scans existing Jellyfin series for missing episodes and provisions them from Mediathek.";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(24).Ticks
            }
        };
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting scheduled missing episodes scan...");
        var count = await _missingEpisodeService.SyncMissingEpisodesAsync(cancellationToken, progress).ConfigureAwait(false);
        _logger.LogInformation("Completed scheduled missing episodes scan. Synced/enqueued {Count} episodes.", count);
        progress.Report(100);
    }
}
