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
    internal static (string CanonicalTitle, int SeasonNumber) ResolveCanonicalSeriesAndSeason(string showTitle, string showSlug)
    {
        var combined = $"{showTitle} {showSlug}";
        if (combined.Contains("santa claus", StringComparison.OrdinalIgnoreCase) &&
            combined.Contains("rascal", StringComparison.OrdinalIgnoreCase))
        {
            return ("Rascal does not dream of bunny girl senpai", 2);
        }

        return (showTitle, 1);
    }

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

        MergeSantaClausIntoRascalSeason2(tvRoot, logger);
        return migrated;
    }

    private static void MergeSantaClausIntoRascalSeason2(string tvRoot, ILogger logger)
    {
        var srcShow = Path.Combine(tvRoot, "Rascal does not dream of santa claus");
        if (!Directory.Exists(srcShow))
        {
            return;
        }

        var srcSeason = Path.Combine(srcShow, "Season 01");
        var destShow = Path.Combine(tvRoot, "Rascal does not dream of bunny girl senpai");
        var destSeason = Path.Combine(destShow, "Season 02");
        Directory.CreateDirectory(destSeason);

        if (Directory.Exists(srcSeason))
        {
            foreach (var file in Directory.GetFiles(srcSeason))
            {
                var fileName = Path.GetFileName(file)
                    .Replace("Rascal does not dream of santa claus", "Rascal does not dream of bunny girl senpai", StringComparison.OrdinalIgnoreCase)
                    .Replace(" - S01E", " - S02E", StringComparison.OrdinalIgnoreCase);
                var destFile = Path.Combine(destSeason, fileName);
                if (file.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase))
                {
                    var nfoText = File.ReadAllText(file).Replace("<season>1</season>", "<season>2</season>", StringComparison.OrdinalIgnoreCase);
                    File.WriteAllText(destFile, nfoText);
                    File.Delete(file);
                }
                else if (!File.Exists(destFile))
                {
                    File.Move(file, destFile);
                }
                else
                {
                    File.Delete(file);
                }
            }
        }

        try
        {
            Directory.Delete(srcShow, recursive: true);
            logger.LogInformation("Merged 'Rascal does not dream of santa claus' into '{DestShow}' Season 02", destShow);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not clean up {SrcShow} after merging into Season 02", srcShow);
        }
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
