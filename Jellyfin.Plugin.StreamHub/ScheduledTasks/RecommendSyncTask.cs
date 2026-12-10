using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Services.Recommendations;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.ScheduledTasks;

/// <summary>
/// Dedicated scheduled task for SuggestArr-parity automated recommendations and provisioning.
/// </summary>
public class RecommendSyncTask : IScheduledTask
{
    private readonly AiRecommendationService _recommendationService;
    private readonly ILogger<RecommendSyncTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecommendSyncTask"/> class.
    /// </summary>
    public RecommendSyncTask(
        AiRecommendationService recommendationService,
        ILogger<RecommendSyncTask> logger)
    {
        _recommendationService = recommendationService;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Auto-Recommend & Provision (SuggestArr Parity)";

    /// <inheritdoc />
    public string Key => "AnimeKaiAutoRecommendTask";

    /// <inheritdoc />
    public string Description => "Analyzes user watch history (Jellyfin, Emby, AnimeKai), applies configured quality/genre/year filters, and provisions recommendations to Seerr or AnimeKai.";

    /// <inheritdoc />
    public string Category => "Live TV & Streaming";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.EnableAutoRecommendProvisioning)
        {
            progress.Report(100);
            return;
        }

        _logger.LogInformation("Starting scheduled Auto-Recommend & Provision task (DryRun={DryRun})...", config.AutoRecommendDryRun);
        var count = await _recommendationService.RunAutoProvisionAsync(config, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Auto-Recommend & Provision completed: {Count} titles provisioned.", count);
        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        var intervalHours = Math.Clamp(Plugin.Instance?.Configuration.AutoRecommendIntervalHours ?? 24, 1, 168);
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(intervalHours).Ticks
            }
        };
    }
}
