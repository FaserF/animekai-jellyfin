using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Library;

/// <summary>
/// Reconciles and cleans up stale virtual Mediathek .strm and .nfo files when settings change or features are disabled.
/// Physical downloaded video files are always preserved.
/// </summary>
internal static class VirtualLibraryCleaner
{
    private static readonly HashSet<string> GeneratedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".strm",
        ".nfo"
    };

    /// <summary>
    /// Resolves candidate root directories used by the Mediathek virtual library.
    /// </summary>
    public static IReadOnlyList<string> ResolveCandidateRoots(PluginConfiguration config)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(config.VirtualLibrary.VirtualLibraryPath))
        {
            roots.Add(config.VirtualLibrary.VirtualLibraryPath.Trim());
        }
        else if (Directory.Exists("/data/mediathek"))
        {
            roots.Add("/data/mediathek");
        }

        return roots.ToList();
    }

    /// <summary>
    /// Removes all generated virtual library .strm/.nfo files and empty directories when VirtualLibrary or Mediathek is disabled.
    /// </summary>
    public static int CleanupDisabledVirtualLibrary(PluginConfiguration config, ILogger logger, CancellationToken cancellationToken)
    {
        int removedFiles = 0;
        foreach (var root in ResolveCandidateRoots(config))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var sub in new[] { "movies", "series" })
            {
                var targetDir = Path.Combine(root, sub);
                if (!Directory.Exists(targetDir))
                {
                    continue;
                }

                removedFiles += DeleteGeneratedFilesAndEmptyDirs(targetDir, logger, cancellationToken);
            }
        }

        if (removedFiles > 0)
        {
            logger.LogInformation("VirtualLibrary cleanup removed {Count} stale .strm/.nfo file(s) because virtual library sync is disabled.", removedFiles);
        }

        return removedFiles;
    }

    /// <summary>
    /// Prunes generated .strm/.nfo files in a directory tree that are not in <paramref name="keepPaths"/>.
    /// </summary>
    public static int PruneStaleGeneratedFiles(string directory, ISet<string> keepPaths, ILogger logger, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        int removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ext = Path.GetExtension(file);
                if (!GeneratedExtensions.Contains(ext))
                {
                    continue;
                }

                if (keepPaths.Contains(file))
                {
                    continue;
                }

                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to delete stale generated file {Path}", file);
                }
            }

            RemoveEmptyDirectories(directory, logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to prune stale generated files in {Path}", directory);
        }

        return removed;
    }

    private static int DeleteGeneratedFilesAndEmptyDirs(string directory, ILogger logger, CancellationToken cancellationToken)
    {
        int removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!GeneratedExtensions.Contains(Path.GetExtension(file)))
                {
                    continue;
                }

                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to delete virtual library file {Path}", file);
                }
            }

            RemoveEmptyDirectories(directory, logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to clean virtual library directory {Path}", directory);
        }

        return removed;
    }

    private static void RemoveEmptyDirectories(string rootDir, ILogger logger)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(rootDir))
            {
                RemoveEmptyDirectories(dir, logger);
            }

            if (!Directory.EnumerateFileSystemEntries(rootDir).Any())
            {
                Directory.Delete(rootDir, false);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to remove empty directory {Path}", rootDir);
        }
    }
}
