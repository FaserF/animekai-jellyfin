using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Services.Newsletter;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.StreamHub.ScheduledTasks;

/// <summary>
/// Scheduled task that sends the built-in StreamHub Jellyfin Newsletter.
/// </summary>
public sealed class NewsletterSyncTask : IScheduledTask
{
    private readonly JellyfinNewsletterService _newsletterService;

    /// <summary>
    /// Initializes a new instance of the <see cref="NewsletterSyncTask"/> class.
    /// </summary>
    public NewsletterSyncTask(JellyfinNewsletterService newsletterService)
    {
        _newsletterService = newsletterService;
    }

    /// <inheritdoc />
    public string Name => "Send Jellyfin Newsletter";

    /// <inheritdoc />
    public string Key => "StreamHubNewsletter";

    /// <inheritdoc />
    public string Description => "Sends the StreamHub weekly highlights email for newly added Jellyfin and Emby media (excluding YouTube & Anime).";

    /// <inheritdoc />
    public string Category => "StreamHub";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null || !config.EnableNewsletter)
        {
            progress.Report(100);
            return;
        }

        progress.Report(10);
        await _newsletterService.SendNewsletterAsync(config, cancellationToken: cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.WeeklyTrigger,
            DayOfWeek = DayOfWeek.Friday,
            TimeOfDayTicks = TimeSpan.FromHours(13).Ticks
        }
    };
}
