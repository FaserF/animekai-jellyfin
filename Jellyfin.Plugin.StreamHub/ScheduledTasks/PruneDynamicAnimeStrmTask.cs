using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.ScheduledTasks;

/// <summary>
/// Manual cleanup task that removes dynamic Consumet &amp; Movies/TV .strm/.nfo files
/// while explicitly preserving static Fan-Edit directories (ReZero, One Pace, Naruto Kai, Bleach Kai).
/// </summary>
public sealed class PruneDynamicAnimeStrmTask : IScheduledTask
{
    private static readonly HashSet<string> PreservedFanEditFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "ReZero",
        "ReZero - The Perfect Run",
        "Re:Zero - The Perfect Run",
        "One Pace",
        "Naruto Kai",
        "Bleach Kai"
    };

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<PruneDynamicAnimeStrmTask> _logger;

    public PruneDynamicAnimeStrmTask(ILibraryManager libraryManager, ILogger<PruneDynamicAnimeStrmTask> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public string Name => "Prune Dynamic AnimeKai .strm Catalogs (Preserve Fan-Edits)";
    public string Key => "PruneDynamicAnimeStrmTask";
    public string Description => "Deletes dynamic Consumet and Movies/TV .strm/.nfo files while keeping Re:Zero, One Pace, Naruto Kai, and Bleach Kai intact.";
    public string Category => "Anime Kai & Fan-Edits";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var removed = 0;

        var roots = new[]
        {
            !string.IsNullOrWhiteSpace(config.DedicatedStoragePath) ? Path.Combine(config.DedicatedStoragePath.Trim(), "tv") : "/data/animekai/tv",
            !string.IsNullOrWhiteSpace(config.MoviesStoragePath) ? config.MoviesStoragePath.Trim() : "/data/streams/movies",
            !string.IsNullOrWhiteSpace(config.TvStoragePath) ? config.TvStoragePath.Trim() : "/data/streams/tv"
        };

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;

            foreach (var dir in Directory.GetDirectories(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folderName = Path.GetFileName(dir);
                if (PreservedFanEditFolders.Contains(folderName))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
                {
                    if (file.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ||
                        file.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(file);
                        removed++;
                    }
                }
            }
        }

        _logger.LogInformation("Pruned {Count} dynamic AnimeKai .strm/.nfo files (Fan-Edits preserved)", removed);
        if (removed > 0)
        {
            _libraryManager.QueueLibraryScan();
        }

        progress.Report(100);
        return Task.CompletedTask;
    }
}
