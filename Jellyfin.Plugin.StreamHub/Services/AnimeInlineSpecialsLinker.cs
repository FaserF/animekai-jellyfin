using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Universally computes inline Jellyfin season placement (&lt;airsbefore_season&gt;/&lt;airsbefore_episode&gt;/&lt;airsafter_season&gt;)
/// for Season 00 specials and links companion anime movies inline into their parent TV series Season 00.
/// </summary>
internal static class AnimeInlineSpecialsLinker
{
    private static readonly Regex EpisodeNumRegex = new(@"S0*(?<s>\d+)E0*(?<e>\d+)(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> SkipFanEdits = new(StringComparer.OrdinalIgnoreCase)
    {
        "One Pace", "Naruto Kai", "Bleach Kai"
    };

    internal static async Task SyncAllInlineSpecialsAndMoviesAsync(
        string storageRoot,
        IReadOnlyList<string> tvRoots,
        ILogger logger,
        CancellationToken cancellationToken,
        ILibraryManager? libraryManager = null)
    {
        var allTvRoots = tvRoots
            .Append(AnimeStorageLinker.ResolveTvStorageRoot(storageRoot))
            .Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var moviesRoot = AnimeStorageLinker.ResolveMoviesStorageRoot(storageRoot);
        var linkedMovies = 0;
        var placedSpecials = 0;

        // 1. Build parent TV series index once
        var seriesDirs = new List<(string Dir, string NormKey, string CleanName)>();
        foreach (var root in allTvRoots)
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (SkipFanEdits.Contains(name))
                    {
                        continue;
                    }

                    var clean = CleanTitleKey(name);
                    var norm = NormalizeAlphaNum(clean);
                    if (norm.Length >= 5)
                    {
                        seriesDirs.Add((dir, norm, clean));
                    }
                }
            }
            catch (IOException)
            {
                // Ignore transient FUSE errors
            }
        }

        // 2. Link anime movies inline into their parent TV series Season 00
        var movieRoots = new[] { moviesRoot, "/data/movies" }
            .Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var mr in movieRoots)
        {
            foreach (var movieDir in Directory.EnumerateDirectories(mr))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (await TryLinkMovieToParentSeriesAsync(movieDir, seriesDirs, cancellationToken).ConfigureAwait(false))
                    {
                        linkedMovies++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Could not inline-link movie {MovieDir}", movieDir);
                }
            }
        }

        // 3. Ensure all Season 00 specials have airsbefore_season / airsafter_season placement tags
        foreach (var (dir, _, _) in seriesDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                placedSpecials += PlaceSeasonZeroSpecials(dir);
            }
            catch (IOException)
            {
                // Ignore transient FUSE errors
            }
        }

        // 4. Also link Season 00 episodes directly in Jellyfin's library DB (handles .strm episodes without .nfo files)
        if (libraryManager != null)
        {
            placedSpecials += await SyncLibrarySeasonZeroSpecialsAsync(libraryManager, logger, cancellationToken).ConfigureAwait(false);
        }

        if (linkedMovies > 0 || placedSpecials > 0)
        {
            logger.LogInformation(
                "Inline specials linker: linked {Movies} anime movies and placed {Specials} Season 00 specials inline.",
                linkedMovies,
                placedSpecials);
        }
    }

    internal static int PlaceSeasonZeroSpecials(string seriesDir)
    {
        var s0Dir = Path.Combine(seriesDir, "Season 00");
        if (!Directory.Exists(s0Dir))
        {
            return 0;
        }

        var regular = CollectRegularEpisodeDates(seriesDir);
        var maxRegularSeason = regular.Count > 0
            ? regular.Max(r => r.Season)
            : GetHighestRegularSeason(seriesDir);
        if (regular.Count == 0 && maxRegularSeason <= 0)
        {
            return 0;
        }

        var updated = 0;
        foreach (var nfo in Directory.EnumerateFiles(s0Dir, "*.nfo"))
        {
            if (string.Equals(Path.GetFileName(nfo), "season.nfo", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var doc = XDocument.Load(nfo);
                var root = doc.Root;
                if (root == null) continue;

                var epTitle = (root.Element("title")?.Value ?? string.Empty).Trim();
                var showTitle = (root.Element("showtitle")?.Value ?? string.Empty).Trim();
                var isFanEdit = Path.GetFileName(nfo).Contains("[Arc ", StringComparison.OrdinalIgnoreCase) ||
                                epTitle.Contains("[Arc ", StringComparison.OrdinalIgnoreCase) ||
                                epTitle.Contains("The Perfect Run", StringComparison.OrdinalIgnoreCase) ||
                                showTitle.Contains("The Perfect Run", StringComparison.OrdinalIgnoreCase);

                var existingBefore = root.Element("airsbefore_season");
                var existingAfter = root.Element("airsafter_season");
                if (isFanEdit)
                {
                    if (existingBefore != null || existingAfter != null || root.Element("airsbefore_episode") != null)
                    {
                        existingBefore?.Remove();
                        root.Element("airsbefore_episode")?.Remove();
                        existingAfter?.Remove();
                        var lockFan = root.Element("lockdata");
                        if (lockFan != null) lockFan.Value = "false";
                        doc.Save(nfo);
                        updated++;
                    }
                    continue;
                }

                var hasValidBefore = existingBefore != null && int.TryParse(existingBefore.Value.Trim(), out var bv) && bv > 0;
                var hasValidAfter = existingAfter != null && int.TryParse(existingAfter.Value.Trim(), out var av) && av > 0;
                if (hasValidBefore || hasValidAfter)
                {
                    continue;
                }

                // Remove invalid 0 / non-positive placement tags
                existingBefore?.Remove();
                root.Element("airsbefore_episode")?.Remove();
                existingAfter?.Remove();

                var aired = (root.Element("aired")?.Value ?? string.Empty).Trim();
                if (aired.Length < 10)
                {
                    var yr = (root.Element("year")?.Value ?? string.Empty).Trim();
                    aired = yr.Length == 4 ? $"{yr}-07-01" : string.Empty;
                }
                else
                {
                    aired = aired[..10];
                }

                var (beforeSeason, beforeEp, afterSeason) = ComputeInlinePlacement(aired, regular);
                if (beforeSeason.HasValue && beforeSeason.Value > 0 && beforeEp.HasValue && beforeEp.Value > 0)
                {
                    root.Add(new XElement("airsbefore_season", beforeSeason.Value));
                    root.Add(new XElement("airsbefore_episode", beforeEp.Value));
                }
                else if (afterSeason.HasValue && afterSeason.Value > 0)
                {
                    root.Add(new XElement("airsafter_season", afterSeason.Value));
                }
                else if (maxRegularSeason > 0)
                {
                    root.Add(new XElement("airsafter_season", maxRegularSeason));
                }
                else
                {
                    continue;
                }

                var lockEl = root.Element("lockdata");
                if (lockEl != null)
                {
                    lockEl.Value = "false";
                }

                doc.Save(nfo);
                updated++;
            }
            catch (Exception)
            {
                // Ignore malformed NFO
            }
        }

        return updated;
    }

    private static int GetHighestRegularSeason(string seriesDir)
    {
        var maxSeason = 0;
        foreach (var sDir in Directory.EnumerateDirectories(seriesDir, "Season *"))
        {
            var sName = Path.GetFileName(sDir);
            if (sName.Length > 7 && int.TryParse(sName[7..].Trim(), out var sNum) && sNum > maxSeason)
            {
                maxSeason = sNum;
            }
        }

        return maxSeason;
    }

    internal static (int? AirsBeforeSeason, int? AirsBeforeEpisode, int? AirsAfterSeason) ComputeInlinePlacement(
        string specialAirDate,
        IReadOnlyList<(string AirDate, int Season, int Episode)> sortedRegularEpisodes)
    {
        if (string.IsNullOrWhiteSpace(specialAirDate) || sortedRegularEpisodes.Count == 0)
        {
            return (null, null, null);
        }

        foreach (var ep in sortedRegularEpisodes)
        {
            if (string.CompareOrdinal(ep.AirDate, specialAirDate) >= 0)
            {
                return (ep.Season, ep.Episode, null);
            }
        }

        return (null, null, sortedRegularEpisodes[^1].Season);
    }

    private static async Task<bool> TryLinkMovieToParentSeriesAsync(
        string movieDir,
        IReadOnlyList<(string Dir, string NormKey, string CleanName)> seriesDirs,
        CancellationToken ct)
    {
        var movieNfo = Path.Combine(movieDir, "movie.nfo");
        var strmFile = Directory.EnumerateFiles(movieDir, "*.strm")
            .FirstOrDefault(f => !Path.GetFileName(f).Contains("-trailer.", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(strmFile) || !File.Exists(movieNfo))
        {
            return false;
        }

        var streamUrl = (await File.ReadAllTextAsync(strmFile, ct).ConfigureAwait(false)).Trim();
        if (string.IsNullOrWhiteSpace(streamUrl))
        {
            return false;
        }

        var doc = XDocument.Load(movieNfo);
        var root = doc.Root;
        if (root == null) return false;

        var movieTitle = (root.Element("title")?.Value ?? Path.GetFileName(movieDir)).Trim();
        var normMovie = NormalizeAlphaNum(CleanTitleKey(movieTitle));
        var normFolder = NormalizeAlphaNum(CleanTitleKey(Path.GetFileName(movieDir)));

        // Find best matching parent series (longest prefix match >= 8 chars)
        string? parentDir = null;
        var bestLen = 0;
        foreach (var (sDir, sNorm, _) in seriesDirs)
        {
            if (sNorm.Length < 8) continue;
            if ((normMovie.StartsWith(sNorm, StringComparison.Ordinal) || normFolder.StartsWith(sNorm, StringComparison.Ordinal)) &&
                sNorm.Length > bestLen)
            {
                parentDir = sDir;
                bestLen = sNorm.Length;
            }
        }

        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return false;
        }

        var s0Dir = Path.Combine(parentDir, "Season 00");
        Directory.CreateDirectory(s0Dir);

        // Skip if this movie URL or title is already linked in Season 00
        var maxEp = 0;
        foreach (var existingStrm in Directory.EnumerateFiles(s0Dir, "*.strm"))
        {
            var m = EpisodeNumRegex.Match(Path.GetFileName(existingStrm));
            if (m.Success && int.TryParse(m.Groups["e"].Value, out var en) && en > maxEp)
            {
                maxEp = en;
            }

            try
            {
                var existingUrl = (await File.ReadAllTextAsync(existingStrm, ct).ConfigureAwait(false)).Trim();
                if (string.Equals(existingUrl, streamUrl, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            catch (IOException)
            {
                // ignore
            }
        }

        var nextEp = maxEp + 1;
        var showName = CleanTitleKey(Path.GetFileName(parentDir));
        var safeMovie = string.Join("_", movieTitle.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        var baseName = $"{showName} - S00E{nextEp:D2} - {safeMovie}";
        var dstStrm = Path.Combine(s0Dir, $"{baseName}.strm");
        var dstNfo = Path.Combine(s0Dir, $"{baseName}.nfo");

        await AnimeStorageLinker.WriteIfChangedAsync(dstStrm, streamUrl, ct).ConfigureAwait(false);

        var plot = (root.Element("plot")?.Value ?? string.Empty).Trim();
        var aired = (root.Element("premiered")?.Value ?? root.Element("releasedate")?.Value ?? string.Empty).Trim();
        var year = (root.Element("year")?.Value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(aired) && year.Length == 4)
        {
            aired = $"{year}-07-01";
        }

        var thumb = root.Element("thumb")?.Value?.Trim();
        var runtime = root.Element("runtime")?.Value?.Trim();
        var regular = CollectRegularEpisodeDates(parentDir);
        var (abs, abe, aas) = ComputeInlinePlacement(aired.Length >= 10 ? aired[..10] : aired, regular);
        if (!abs.HasValue && !aas.HasValue)
        {
            var maxS = GetHighestRegularSeason(parentDir);
            if (maxS > 0) aas = maxS;
        }

        var epEl = new XElement("episodedetails",
            new XElement("title", movieTitle),
            new XElement("originaltitle", movieTitle),
            new XElement("showtitle", showName),
            new XElement("season", 0),
            new XElement("episode", nextEp),
            new XElement("plot", plot),
            new XElement("lockdata", "false"));
        if (!string.IsNullOrWhiteSpace(aired)) epEl.Add(new XElement("aired", aired));
        if (!string.IsNullOrWhiteSpace(runtime)) epEl.Add(new XElement("runtime", runtime));
        if (!string.IsNullOrWhiteSpace(thumb)) epEl.Add(new XElement("thumb", thumb));
        if (abs.HasValue && abe.HasValue)
        {
            epEl.Add(new XElement("airsbefore_season", abs.Value));
            epEl.Add(new XElement("airsbefore_episode", abe.Value));
        }
        else if (aas.HasValue)
        {
            epEl.Add(new XElement("airsafter_season", aas.Value));
        }

        var epDoc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), epEl);
        await AnimeStorageLinker.WriteIfChangedAsync(dstNfo, epDoc.Declaration + Environment.NewLine + epDoc, ct).ConfigureAwait(false);
        return true;
    }

    private static List<(string AirDate, int Season, int Episode)> CollectRegularEpisodeDates(string seriesDir)
    {
        var list = new List<(string, int, int)>();
        foreach (var sDir in Directory.EnumerateDirectories(seriesDir, "Season *"))
        {
            var sName = Path.GetFileName(sDir);
            if (string.Equals(sName, "Season 00", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var nfo in Directory.EnumerateFiles(sDir, "*.nfo"))
            {
                if (string.Equals(Path.GetFileName(nfo), "season.nfo", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var doc = XDocument.Load(nfo);
                    var r = doc.Root;
                    if (r == null) continue;
                    var ad = (r.Element("aired")?.Value ?? string.Empty).Trim();
                    if (ad.Length < 10) continue;
                    if (int.TryParse(r.Element("season")?.Value, out var s) && s > 0 &&
                        int.TryParse(r.Element("episode")?.Value, out var e) && e > 0)
                    {
                        list.Add((ad[..10], s, e));
                    }
                }
                catch (Exception)
                {
                    // ignore
                }
            }
        }

        list.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return list;
    }

    internal static async Task<int> SyncLibrarySeasonZeroSpecialsAsync(
        ILibraryManager libraryManager,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var allEpisodes = libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            IsVirtualItem = false,
            Recursive = true
        }).OfType<Episode>().ToList();

        if (allEpisodes.Count == 0)
        {
            return 0;
        }

        var updated = 0;
        foreach (var group in allEpisodes.Where(e => !e.SeriesId.Equals(Guid.Empty)).GroupBy(e => e.SeriesId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var episodes = group.ToList();
            var specials = episodes.Where(e => e.ParentIndexNumber == 0).ToList();
            if (specials.Count == 0)
            {
                continue;
            }

            var regular = new List<(string AirDate, int Season, int Episode)>();
            var maxRegularSeason = 0;
            foreach (var ep in episodes)
            {
                if (ep.ParentIndexNumber is > 0 and var s)
                {
                    if (s > maxRegularSeason) maxRegularSeason = s;
                    if (ep.IndexNumber is > 0 and var e && ep.PremiereDate.HasValue)
                    {
                        regular.Add((ep.PremiereDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), s, e));
                    }
                }
            }

            var seriesDir = libraryManager.GetItemById(group.Key)?.Path;
            if (string.IsNullOrWhiteSpace(seriesDir))
            {
                var samplePath = episodes.Select(e => e.Path).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
                seriesDir = string.IsNullOrWhiteSpace(samplePath)
                    ? null
                    : Path.GetDirectoryName(Path.GetDirectoryName(samplePath));
            }
            if (!string.IsNullOrWhiteSpace(seriesDir) && Directory.Exists(seriesDir))
            {
                var seen = new HashSet<(int, int)>(regular.Select(r => (r.Season, r.Episode)));
                foreach (var nfoEp in CollectRegularEpisodeDates(seriesDir))
                {
                    if (seen.Add((nfoEp.Season, nfoEp.Episode)))
                    {
                        regular.Add(nfoEp);
                    }
                }

                maxRegularSeason = Math.Max(maxRegularSeason, GetHighestRegularSeason(seriesDir));
            }

            if (regular.Count == 0 && maxRegularSeason <= 0)
            {
                continue;
            }

            regular.Sort((a, b) => string.CompareOrdinal(a.AirDate, b.AirDate));

            foreach (var sp in specials)
            {
                if (IsFanEditEpisode(sp.Path, sp.Name, sp.SeriesName))
                {
                    continue;
                }

                if (sp.AirsBeforeSeasonNumber is > 0 || sp.AirsAfterSeasonNumber is > 0)
                {
                    continue;
                }

                var aired = sp.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(aired) && sp.ProductionYear is >= 1900)
                {
                    aired = $"{sp.ProductionYear.Value}-07-01";
                }

                var (beforeSeason, beforeEp, afterSeason) = ComputeInlinePlacement(aired, regular);
                if (beforeSeason is > 0 && beforeEp is > 0)
                {
                    sp.AirsBeforeSeasonNumber = beforeSeason.Value;
                    sp.AirsBeforeEpisodeNumber = beforeEp.Value;
                    sp.AirsAfterSeasonNumber = null;
                }
                else if (afterSeason is > 0)
                {
                    sp.AirsAfterSeasonNumber = afterSeason.Value;
                    sp.AirsBeforeSeasonNumber = null;
                    sp.AirsBeforeEpisodeNumber = null;
                }
                else if (maxRegularSeason > 0)
                {
                    sp.AirsAfterSeasonNumber = maxRegularSeason;
                    sp.AirsBeforeSeasonNumber = null;
                    sp.AirsBeforeEpisodeNumber = null;
                }
                else
                {
                    continue;
                }

                try
                {
                    await libraryManager.UpdateItemAsync(sp, sp.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                    updated++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Could not update inline placement for Season 00 episode {Name}", sp.Name);
                }
            }
        }

        return updated;
    }

    private static bool IsFanEditEpisode(string? path, string? title, string? showTitle)
    {
        var combined = $"{path} {title} {showTitle}";
        return combined.Contains("[Arc ", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("The Perfect Run", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("One Pace", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("Naruto Kai", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("Bleach Kai", StringComparison.OrdinalIgnoreCase);
    }

    private static string CleanTitleKey(string s)
    {
        var noTag = Regex.Replace(s ?? string.Empty, @"\s*\[(?:tvdb|tmdb|imdb)id-[^\]]+\]\s*", string.Empty, RegexOptions.IgnoreCase);
        return Regex.Replace(noTag, @"\s*\(\d{4}\)\s*$", string.Empty).Trim();
    }

    private static string NormalizeAlphaNum(string s) =>
        new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
