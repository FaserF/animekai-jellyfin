using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Migrates legacy flat /data/animekai/{Title} directories into typed /tv and /movies subdirectories,
/// unifies multi-season series, and maps specials cleanly into existing library Season 00 folders.
/// </summary>
internal static class AnimeStorageMigration
{
    internal static HashSet<int> GetExistingSpecialEpisodeNumbers(string seriesDir) =>
        AnimeSeasonMapper.GetExistingSpecialEpisodeNumbers(seriesDir);

    internal static async Task<int> TrySyncSpecialsToExistingSeriesAsync(
        ILibraryManager libraryManager,
        ConsumetAnimeInfo info,
        string rawShowTitle,
        string showSlug,
        EnrichedSeriesMeta? enriched,
        Func<string, string, Task<string?>> resolveEpisodeUrlAsync,
        ILogger logger,
        CancellationToken cancellationToken,
        System.Net.Http.HttpClient? httpClient = null)
    {
        var tvRoots = (libraryManager.GetVirtualFolders() ?? new List<MediaBrowser.Model.Entities.VirtualFolderInfo>())
            .Where(v => string.Equals(v.CollectionType?.ToString(), "tvshows", StringComparison.OrdinalIgnoreCase))
            .SelectMany(v => v.Locations ?? Array.Empty<string>())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();
        if (!tvRoots.Contains("/data/tv", StringComparer.OrdinalIgnoreCase) && Directory.Exists("/data/tv"))
        {
            tvRoots.Add("/data/tv");
        }

        var (canonicalBase, _, _, isSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(rawShowTitle, showSlug, enriched, tvRoots);
        if (isSpecial && (info.Episodes?.Count ?? 0) > 6 &&
            !rawShowTitle.Contains("OVA", StringComparison.OrdinalIgnoreCase) &&
            !rawShowTitle.Contains("Special", StringComparison.OrdinalIgnoreCase) &&
            !showSlug.Contains("special", StringComparison.OrdinalIgnoreCase))
        {
            isSpecial = false;
        }

        if (!isSpecial)
        {
            return -1;
        }

        var existingDir = AnimeSeasonMapper.FindExistingSeriesDir(canonicalBase, tvRoots);
        if (string.IsNullOrWhiteSpace(existingDir))
        {
            return -1;
        }

        var s00Dir = Path.Combine(existingDir, "Season 00");
        Directory.CreateDirectory(s00Dir);
        var existingNums = AnimeSeasonMapper.GetExistingSpecialEpisodeNumbers(existingDir);
        var showName = Path.GetFileName(existingDir);
        if (enriched == null && httpClient != null)
        {
            var nfoHints = ConsumetEpisodeFallbackEnricher.ReadExistingNfoHints(Path.Combine(existingDir, "tvshow.nfo"));
            enriched = await ConsumetMetadataEnricher.FetchAsync(
                httpClient,
                rawShowTitle,
                logger,
                cancellationToken,
                expectMovie: false,
                targetSeason: 0,
                nfoHints: nfoHints).ConfigureAwait(false);
        }

        var synced = 0;

        foreach (var ep in info.Episodes ?? new List<ConsumetEpisode>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawEpTitle = string.IsNullOrWhiteSpace(ep.Title) ? $"Episode {ep.Number}" : ep.Title;
            var s00Ep = ep.Number;
            if (existingNums.Contains(s00Ep))
            {
                continue;
            }

            EnrichedEpisodeMeta? epMeta = null;
            enriched?.Episodes.TryGetValue(s00Ep, out epMeta);
            var epDisplayTitle = !string.IsNullOrWhiteSpace(epMeta?.Title) &&
                                 AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(rawEpTitle, showName)
                ? epMeta.Title!
                : (!string.IsNullOrWhiteSpace(epMeta?.Title) ? epMeta.Title! : rawEpTitle);
            var epPlot = !string.IsNullOrWhiteSpace(epMeta?.Overview) ? epMeta.Overview : (ep.Description ?? enriched?.Plot);
            var epThumb = !string.IsNullOrWhiteSpace(epMeta?.ImageUrl) ? epMeta.ImageUrl : (ep.Image ?? enriched?.PosterUrl ?? info.Image);
            var sBase = $"{SanitizeFile(Regex.Replace(showName, @"\s*\(\d{4}\)\s*$", string.Empty))} - S00E{s00Ep:D2} - {SanitizeFile(epDisplayTitle)}";
            var strmPath = Path.Combine(s00Dir, $"{sBase}.strm");
            var url = await resolveEpisodeUrlAsync(strmPath, ep.Id).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(url))
            {
                await AnimeStorageLinker.WriteIfChangedAsync(strmPath, url, cancellationToken).ConfigureAwait(false);
                var epNfo = AnimeStorageLinker.BuildEpisodeNfo(epDisplayTitle, showName, 0, s00Ep, epPlot, epThumb, rating: epMeta?.Rating ?? enriched?.Rating, aired: epMeta?.AirDate);
                await AnimeStorageLinker.WriteIfChangedAsync(Path.Combine(s00Dir, $"{sBase}.nfo"), epNfo, cancellationToken).ConfigureAwait(false);
                existingNums.Add(s00Ep);
                synced++;
                logger.LogInformation("Synced missing special S00E{Ep:D2} into {Dir}", s00Ep, s00Dir);
            }
        }

        return synced;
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
               titleOrSlug.Contains("tears of the azure sea", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("heavens feel", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("heaven's feel", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("presage flower", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("lost butterfly", StringComparison.OrdinalIgnoreCase) ||
               titleOrSlug.Contains("spring song", StringComparison.OrdinalIgnoreCase);
    }

    internal static int MigrateLegacyFlatLayout(string storageRoot, ILogger logger, IReadOnlyList<string>? tvLibraryRoots = null)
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

            migrated += MoveLegacyFolder(dir, name, tvRoot, moviesRoot, logger);
        }

        // Also re-check tvRoot for misplaced movies (e.g. Dreaming Girl with 2 entries)
        foreach (var dir in Directory.GetDirectories(tvRoot))
        {
            var name = Path.GetFileName(dir);
            if (IsMovieHint(name) && CountMediaFiles(dir) <= 2)
            {
                var destDir = Path.Combine(moviesRoot, name);
                if (!Directory.Exists(destDir))
                {
                    Directory.Move(dir, destDir);
                    migrated++;
                }
                else
                {
                    MergeDirectoryContents(dir, destDir);
                    TryDeleteEmptyDir(dir);
                }

                NormalizeMigratedMovieFolder(destDir, name, logger);
            }
        }

        MergeSantaClausIntoRascalSeason2(tvRoot, logger);

        if (tvLibraryRoots is { Count: > 0 })
        {
            migrated += MigrateSlimeSpecialsIntoExistingSeries(tvRoot, tvLibraryRoots, logger);
        }

        return migrated;
    }

    private static int MoveLegacyFolder(string dir, string name, string tvRoot, string moviesRoot, ILogger logger)
    {
        try
        {
            var isMovie = File.Exists(Path.Combine(dir, "movie.nfo")) ||
                          (IsMovieHint(name) && CountMediaFiles(dir) <= 2);

            var targetParent = isMovie ? moviesRoot : tvRoot;
            var destDir = Path.Combine(targetParent, name);

            if (!Directory.Exists(destDir))
            {
                Directory.Move(dir, destDir);
                logger.LogInformation("Migrated legacy AnimeKai folder '{Name}' -> {Dest}", name, destDir);
            }
            else
            {
                MergeDirectoryContents(dir, destDir);
                TryDeleteEmptyDir(dir);
            }

            if (isMovie)
            {
                NormalizeMigratedMovieFolder(destDir, name, logger);
            }

            return 1;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to migrate legacy AnimeKai folder {Dir}", dir);
            return 0;
        }
    }

    private static int MigrateSlimeSpecialsIntoExistingSeries(string tvRoot, IReadOnlyList<string> tvLibraryRoots, ILogger logger)
    {
        var moved = 0;

        foreach (var dir in Directory.GetDirectories(tvRoot))
        {
            var folderName = Path.GetFileName(dir);
            var (canonicalBase, _, _, isSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(folderName, folderName, null, tvLibraryRoots);
            if (!isSpecial)
            {
                continue;
            }

            var targetSeriesDir = AnimeSeasonMapper.FindExistingSeriesDir(canonicalBase, tvLibraryRoots);
            if (string.IsNullOrWhiteSpace(targetSeriesDir) || string.Equals(targetSeriesDir, dir, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var targetSeason00 = Path.Combine(targetSeriesDir, "Season 00");
            Directory.CreateDirectory(targetSeason00);
            var targetExisting = GetExistingSpecialEpisodeNumbers(targetSeriesDir);
            var targetShowName = Regex.Replace(Path.GetFileName(targetSeriesDir), @"\s*\(\d{4}\)\s*$", string.Empty);

            var s01Dir = Path.Combine(dir, "Season 01");
            if (Directory.Exists(s01Dir))
            {
                foreach (var strm in Directory.GetFiles(s01Dir, "*.strm").OrderBy(f => f))
                {
                    var nfo = Path.ChangeExtension(strm, ".nfo");
                    var epNum = ParseEpisodeNumberFromFilename(Path.GetFileName(strm));
                    var rawTitle = Regex.Replace(Path.GetFileNameWithoutExtension(strm), @"^.*?\bS\d+E\d+\s*-\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
                    if (targetExisting.Contains(epNum))
                    {
                        logger.LogInformation("Skipping special S00E{Ep:D2} ({Title}): already present in {Dir}", epNum, rawTitle, targetSeason00);
                        continue;
                    }

                    var targetBase = $"{SanitizeFile(targetShowName)} - S00E{epNum:D2} - {SanitizeFile(rawTitle)}";
                    var targetStrm = Path.Combine(targetSeason00, $"{targetBase}.strm");
                    var targetNfo = Path.Combine(targetSeason00, $"{targetBase}.nfo");
                    File.Copy(strm, targetStrm, overwrite: false);
                    if (File.Exists(nfo))
                    {
                        var nfoXml = RewriteNfoAsSeason00(File.ReadAllText(nfo), epNum, rawTitle);
                        File.WriteAllText(targetNfo, nfoXml);
                    }

                    targetExisting.Add(epNum);
                    moved++;
                    logger.LogInformation("Mapped missing special S00E{Ep:D2} -> {Target}", epNum, targetStrm);
                }
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                logger.LogInformation("Removed redundant Slime special folder {Folder}", dir);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete redundant Slime special folder {Folder}", dir);
            }
        }

        return moved;
    }

    private static int ParseEpisodeNumberFromFilename(string fileName)
    {
        var m = Regex.Match(fileName, @"S\d+E(\d+)", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 1;
    }

    private static string RewriteNfoAsSeason00(string xml, int s00Ep, string title)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            if (doc.Root != null)
            {
                doc.Root.SetElementValue("season", 0);
                doc.Root.SetElementValue("episode", s00Ep);
                if (!string.IsNullOrWhiteSpace(title) && !title.StartsWith("Episode ", StringComparison.OrdinalIgnoreCase))
                {
                    doc.Root.SetElementValue("title", title);
                }
            }

            return doc.Declaration != null ? doc.Declaration + Environment.NewLine + doc : doc.ToString();
        }
        catch
        {
            return xml;
        }
    }

    private static int CountMediaFiles(string dir) =>
        Directory.GetFiles(dir, "*.strm", SearchOption.AllDirectories).Length +
        Directory.GetFiles(dir, "*.mkv", SearchOption.AllDirectories).Length +
        Directory.GetFiles(dir, "*.mp4", SearchOption.AllDirectories).Length;

    private static string SanitizeFile(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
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

            Directory.Delete(seasonDir, recursive: true);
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
