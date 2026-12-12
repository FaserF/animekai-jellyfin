using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Services.Misc;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.StreamHub.ScheduledTasks;

/// <summary>
/// Scheduled task for synchronizing the optional isolated Misc library.
/// </summary>
public sealed class MiscSyncTask(MiscSyncService syncService) : IScheduledTask
{
    /// <inheritdoc />
    public string Name => "StreamHub Misc Library Sync";

    /// <inheritdoc />
    public string Key => "StreamHubMiscSync";

    /// <inheritdoc />
    public string Description => "Synchronizes configured Misc subscriptions and enforces user isolation when enabled.";

    /// <inheritdoc />
    public string Category => "StreamHub";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        await syncService.SyncAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(12).Ticks
            }
        };
    }
}
