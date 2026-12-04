using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services;

/// <summary>
/// Migrates legacy flat /data/animekai/{Title} directories into typed /tv and /movies subdirectories.
/// </summary>
internal static class AnimeStorageMigration
{
    internal static bool IsMovieHint(string titleOrSlug)
    {
        if (string.IsNullOrWhiteSpace(titleOrSlug))
        {
            return false;
        }

        return titleOrSlug.Contains("movie", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("ordinal scale", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("extra edition", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("dreaming girl", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("knapsack kid", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("sister venturing out", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("scarlet bond", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("tears of the azure sea", StringComparison.OrdinalIgnoreCase);
    }

    internal static int MigrateLegacyFlatLayout(string storageRoot, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(storageRoot) || !Directory.Exists(storageRoot))
        {
            return 0;
        }

        var tvRoot = AnimeStorageLinker.ResolveTvStorageRoot(storageRoot);
        var moviesRoot = AnimeStorageLinker.ResolveMoviesStorageRoot(storageRoot);
        Directory.CreateDirectory(tvRoot);
        Directory.CreateDirectory(moviesRoot);

        var migrated = 0;
        foreach (var dir in Directory.GetDirectories(storageRoot))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, "tv", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "movies", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var mediaFiles = Directory.GetFiles(dir, "*.strm", SearchOption.AllDirectories)
                    .Concat(Directory.GetFiles(dir, "*.mkv", SearchOption.AllDirectories))
                    .Concat(Directory.GetFiles(dir, "*.mp4", SearchOption.AllDirectories))
                    .ToList();

                var isMovie = File.Exists(Path.Combine(dir, "movie.nfo")) ||
                              (IsMovieHint(name) && mediaFiles.Count <= 1);

                var targetParent = isMovie ? moviesRoot : tvRoot;
                var destDir = Path.Combine(targetParent, name);

                if (!Directory.Exists(destDir))
                {
                    Directory.Move(dir, destDir);
                    migrated++;
                    logger.LogInformation("Migrated legacy AnimeKai folder '{Name}' -> {Dest}", name, destDir);
                }
                else
                {
                    MergeDirectoryContents(dir, destDir);
                    TryDeleteEmptyDir(dir);
                    migrated++;
                }

                if (isMovie)
                {
                    NormalizeMigratedMovieFolder(destDir, name, logger);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to migrate legacy AnimeKai folder {Dir}", dir);
            }
        }

        return migrated;
    }

    private static void NormalizeMigratedMovieFolder(string movieDir, string movieName, ILogger logger)
    {
        var seasonDir = Path.Combine(movieDir, "Season 01");
        if (Directory.Exists(seasonDir))
        {
            var strm = Directory.GetFiles(seasonDir, "*.strm").FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(strm))
            {
                var targetStrm = Path.Combine(movieDir, $"{movieName}.strm");
                if (!File.Exists(targetStrm))
                {
                    File.Move(strm, targetStrm);
                }
            }

            foreach (var leftover in Directory.GetFiles(seasonDir, "*.nfo"))
            {
                File.Delete(leftover);
            }

            TryDeleteEmptyDir(seasonDir);
        }

        var tvNfo = Path.Combine(movieDir, "tvshow.nfo");
        var movieNfo = Path.Combine(movieDir, "movie.nfo");
        if (File.Exists(tvNfo) && !File.Exists(movieNfo))
        {
            try
            {
                var doc = XDocument.Load(tvNfo);
                if (doc.Root != null)
                {
                    doc.Root.Name = "movie";
                    doc.Root.Elements("showtitle").Remove();
                    doc.Root.Elements("status").Remove();
                    doc.Save(movieNfo);
                }

                File.Delete(tvNfo);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not convert tvshow.nfo to movie.nfo in {Dir}", movieDir);
            }
        }
    }

    private static void MergeDirectoryContents(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            if (!File.Exists(destFile))
            {
                File.Move(file, destFile);
            }
            else
            {
                File.Delete(file);
            }
        }

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            MergeDirectoryContents(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
            TryDeleteEmptyDir(subDir);
        }
    }

    private static void TryDeleteEmptyDir(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of empty legacy folders
        }
    }
}
