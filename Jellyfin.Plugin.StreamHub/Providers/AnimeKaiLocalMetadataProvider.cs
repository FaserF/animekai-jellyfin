using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Jellyfin.Data.Enums;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers;

/// <summary>
/// Shared NFO reader for Anime Kai &amp; Fan-Edits local metadata providers and DB synchronization.
/// Ensures Jellyfin honors generated .nfo metadata even when built-in NFO readers are disabled.
/// </summary>
internal static class AnimeKaiNfoReader
{
    internal static bool IsExternalPluginLibraryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return path.Contains("/emby", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("\\emby", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("/youtube", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("\\youtube", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("mediathek", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAnimeKaiPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsExternalPluginLibraryPath(path))
        {
            return false;
        }

        return path.Contains("/animekai/", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("\\animekai\\", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("One Pace", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("OnePace", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("Naruto Kai", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("NarutoKai", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("Bleach Kai", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("BleachKai", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("[Arc ", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("[The Perfect Run]", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ResolveNfoPath(string? itemPath, Type itemType)
    {
        if (string.IsNullOrWhiteSpace(itemPath) || !IsAnimeKaiPath(itemPath))
        {
            return null;
        }

        if (itemType == typeof(Movie))
        {
            var dir = Path.GetDirectoryName(itemPath);
            var movieNfo = !string.IsNullOrWhiteSpace(dir) ? Path.Combine(dir, "movie.nfo") : null;
            if (!string.IsNullOrWhiteSpace(movieNfo) && File.Exists(movieNfo))
            {
                return movieNfo;
            }

            var sidecarNfo = Path.ChangeExtension(itemPath, ".nfo");
            return !string.IsNullOrWhiteSpace(sidecarNfo) && File.Exists(sidecarNfo) ? sidecarNfo : null;
        }

        if (itemType == typeof(Series))
        {
            var nfo = Path.Combine(itemPath, "tvshow.nfo");
            return File.Exists(nfo) ? nfo : null;
        }

        if (itemType == typeof(Season))
        {
            var nfo = Path.Combine(itemPath, "season.nfo");
            return File.Exists(nfo) ? nfo : null;
        }

        if (itemType == typeof(Episode))
        {
            var nfo = Path.ChangeExtension(itemPath, ".nfo");
            if (!string.IsNullOrWhiteSpace(nfo) && File.Exists(nfo))
            {
                return nfo;
            }

            var baseItemPath = itemPath
                .Replace(" - [English (Dub)].strm", ".nfo", StringComparison.OrdinalIgnoreCase)
                .Replace(" - [Japanese (Sub)].strm", ".nfo", StringComparison.OrdinalIgnoreCase);
            return baseItemPath.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase) && File.Exists(baseItemPath)
                ? baseItemPath
                : null;
        }

        return null;
    }

    internal static bool ApplyNfoToItem(BaseItem item, string nfoPath)
    {
        var doc = XDocument.Load(nfoPath);
        var root = doc.Root;
        if (root == null)
        {
            return false;
        }

        var changed = false;

        var showTitleFromNfo = root.Element("showtitle")?.Value?.Trim();
        var title = root.Element("title")?.Value?.Trim();
        var isGenericEpisodeTitle = item is Episode epItem &&
            AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(title, showTitleFromNfo ?? epItem.SeriesName);

        if (!string.IsNullOrWhiteSpace(title) &&
            !(item is Episode epCheck && AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(title, showTitleFromNfo ?? epCheck.SeriesName)) &&
            !string.Equals(item.Name, title, StringComparison.Ordinal))
        {
            item.Name = title;
            item.SortName = null;
            changed = true;
        }

        var originalTitle = root.Element("originaltitle")?.Value?.Trim();
        if (!string.IsNullOrWhiteSpace(originalTitle) &&
            !(item is Episode epOrig && AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(originalTitle, showTitleFromNfo ?? epOrig.SeriesName)) &&
            !string.Equals(item.OriginalTitle, originalTitle, StringComparison.Ordinal))
        {
            item.OriginalTitle = originalTitle;
            changed = true;
        }

        if (item is Episode && isGenericEpisodeTitle && item.IsLocked)
        {
            item.IsLocked = false;
            changed = true;
        }

        var plot = root.Element("plot")?.Value?.Trim();
        var isPlaceholderPlot = !string.IsNullOrEmpty(plot) &&
            plot.StartsWith("Streamed via ", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(plot) && !isPlaceholderPlot && !string.Equals(item.Overview, plot, StringComparison.Ordinal))
        {
            item.Overview = plot;
            changed = true;
        }
        else if (isPlaceholderPlot && !string.IsNullOrEmpty(item.Overview) &&
                 item.Overview.StartsWith("Streamed via ", StringComparison.OrdinalIgnoreCase))
        {
            item.Overview = null;
            changed = true;
        }

        if (item is Series or Movie)
        {
            changed |= ApplySeriesAndMovieFields(item, root);
        }
        else if (item is Season season)
        {
            if (int.TryParse(root.Element("seasonnumber")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sNum) &&
                season.IndexNumber != sNum)
            {
                season.IndexNumber = sNum;
                changed = true;
            }
        }
        else if (item is Episode ep)
        {
            if (int.TryParse(root.Element("season")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epSeason) &&
                ep.ParentIndexNumber != epSeason)
            {
                ep.ParentIndexNumber = epSeason;
                changed = true;
            }

            if (int.TryParse(root.Element("episode")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epNum) &&
                ep.IndexNumber != epNum)
            {
                ep.IndexNumber = epNum;
                changed = true;
            }

            if (IsFanEditPath(item.Path))
            {
                if (ep.AirsBeforeSeasonNumber.HasValue || ep.AirsAfterSeasonNumber.HasValue || ep.AirsBeforeEpisodeNumber.HasValue)
                {
                    ep.AirsBeforeSeasonNumber = null;
                    ep.AirsAfterSeasonNumber = null;
                    ep.AirsBeforeEpisodeNumber = null;
                    changed = true;
                }
            }
            else if (ep.ParentIndexNumber == 0)
            {
                if (int.TryParse(root.Element("airsbefore_season")?.Value ?? root.Element("displayseason")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var abs) &&
                    ep.AirsBeforeSeasonNumber != abs)
                {
                    ep.AirsBeforeSeasonNumber = abs;
                    changed = true;
                }

                if (int.TryParse(root.Element("airsafter_season")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aas) &&
                    ep.AirsAfterSeasonNumber != aas)
                {
                    ep.AirsAfterSeasonNumber = aas;
                    changed = true;
                }

                if (int.TryParse(root.Element("airsbefore_episode")?.Value ?? root.Element("displayepisode")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var abe) &&
                    ep.AirsBeforeEpisodeNumber != abe)
                {
                    ep.AirsBeforeEpisodeNumber = abe;
                    changed = true;
                }
            }

            if (IsFanEditPath(item.Path) && ep.ProviderIds != null && ep.ProviderIds.Count > 0)
            {
                ep.ProviderIds.Clear();
                changed = true;
            }

            var epAiredText = root.Element("aired")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(epAiredText) &&
                DateTime.TryParseExact(epAiredText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var airedDate) &&
                ep.PremiereDate != airedDate)
            {
                ep.PremiereDate = airedDate;
                ep.ProductionYear = airedDate.Year;
                changed = true;
            }

            var epRatingText = root.Element("ratings")?.Element("rating")?.Element("value")?.Value?.Trim();
            if (float.TryParse(epRatingText, NumberStyles.Float, CultureInfo.InvariantCulture, out var epRating) &&
                epRating > 0 &&
                (!ep.CommunityRating.HasValue || Math.Abs(ep.CommunityRating.Value - epRating) > 0.01f))
            {
                ep.CommunityRating = epRating;
                changed = true;
            }
        }

        var lockText = root.Element("lockdata")?.Value?.Trim();
        var shouldLock = string.Equals(lockText, "true", StringComparison.OrdinalIgnoreCase) &&
                         !isPlaceholderPlot &&
                         !(item is Episode && isGenericEpisodeTitle);
        if (shouldLock && !item.IsLocked)
        {
            item.IsLocked = true;
            changed = true;
        }
        else if ((isPlaceholderPlot || (item is Movie && string.IsNullOrWhiteSpace(plot))) && item.IsLocked)
        {
            item.IsLocked = false;
            changed = true;
        }

        return changed;
    }

    private static bool IsFanEditPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (path.Contains("One Pace", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("OnePace", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("Naruto Kai", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("NarutoKai", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("Bleach Kai", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("BleachKai", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("[Arc ", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("[The Perfect Run]", StringComparison.OrdinalIgnoreCase));

    private static bool ApplySeriesAndMovieFields(BaseItem item, XElement root)
    {
        var changed = false;

        var ratingText = root.Element("ratings")?.Element("rating")?.Element("value")?.Value?.Trim();
        if (float.TryParse(ratingText, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating) &&
            rating > 0 &&
            (!item.CommunityRating.HasValue || Math.Abs(item.CommunityRating.Value - rating) > 0.01f))
        {
            item.CommunityRating = rating;
            changed = true;
        }

        item.ProviderIds ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (item is Series)
        {
            changed |= SyncProviderId(item.ProviderIds, "Tvdb", root.Element("tvdbid")?.Value?.Trim());
        }

        changed |= SyncProviderId(item.ProviderIds, "Imdb", root.Element("imdbid")?.Value?.Trim());
        changed |= SyncProviderId(item.ProviderIds, "Tmdb", root.Element("tmdbid")?.Value?.Trim());

        var genres = root.Elements("genre").Select(e => e.Value.Trim()).Where(v => !string.IsNullOrEmpty(v)).ToArray();
        if (genres.Length > 0 && (item.Genres == null || !item.Genres.SequenceEqual(genres, StringComparer.Ordinal)))
        {
            item.Genres = genres;
            changed = true;
        }

        var studio = root.Element("studio")?.Value?.Trim();
        if (!string.IsNullOrWhiteSpace(studio) && (item.Studios == null || !item.Studios.Contains(studio, StringComparer.Ordinal)))
        {
            item.Studios = new[] { studio };
            changed = true;
        }

        if (int.TryParse(root.Element("year")?.Value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var prodYear) &&
            prodYear > 1900 && item.ProductionYear != prodYear)
        {
            item.ProductionYear = prodYear;
            changed = true;
        }

        if (int.TryParse(root.Element("runtime")?.Value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rtMinutes) &&
            rtMinutes > 0)
        {
            var ticks = TimeSpan.FromMinutes(rtMinutes).Ticks;
            if (item.RunTimeTicks != ticks)
            {
                item.RunTimeTicks = ticks;
                changed = true;
            }
        }

        return changed;
    }

    private static bool SyncProviderId(Dictionary<string, string> dict, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (dict.TryGetValue(key, out var existing) && string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        dict[key] = value;
        return true;
    }

    internal static async Task SyncNfoMetadataToLibraryAsync(
        ILibraryManager libraryManager,
        string storageRoot,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var items = libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode, BaseItemKind.Movie },
                Recursive = true
            });

            if (items == null || items.Count == 0)
            {
                return;
            }

            var updated = 0;
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(item.Path) || IsExternalPluginLibraryPath(item.Path))
                {
                    continue;
                }

                var inExcludedCollection = libraryManager.GetCollectionFolders(item).Any(cf =>
                    !string.IsNullOrWhiteSpace(cf.Name) &&
                    (cf.Name.Contains("Emby", StringComparison.OrdinalIgnoreCase) ||
                     cf.Name.Contains("YouTube", StringComparison.OrdinalIgnoreCase) ||
                     cf.Name.Contains("Mediathek", StringComparison.OrdinalIgnoreCase)));
                if (inExcludedCollection)
                {
                    continue;
                }

                var isUnderStorage = item.Path.StartsWith(storageRoot, StringComparison.OrdinalIgnoreCase);
                if (!isUnderStorage && !IsAnimeKaiPath(item.Path))
                {
                    continue;
                }

                // Do not overwrite the main parent TV Series when integrated into /data/tv
                if (item is Series && !isUnderStorage)
                {
                    continue;
                }

                var nfoPath = ResolveNfoPath(item.Path, item.GetType());
                if (string.IsNullOrWhiteSpace(nfoPath))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(nfoPath) <= item.DateLastSaved)
                    {
                        continue;
                    }

                    if (ApplyNfoToItem(item, nfoPath))
                    {
                        await libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                        updated++;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not sync NFO metadata for item {Path}", item.Path);
                }
            }

            if (updated > 0)
            {
                logger.LogInformation("Synchronized NFO metadata directly to {Count} Jellyfin library items.", updated);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not synchronize NFO metadata to Jellyfin library database.");
        }
    }
}

/// <summary>
/// Base local metadata provider reading AnimeKai NFO files directly.
/// </summary>
public abstract class AbstractAnimeKaiLocalProvider<TItem> : ILocalMetadataProvider<TItem>, IHasItemChangeMonitor, IHasOrder
    where TItem : BaseItem, new()
{
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AbstractAnimeKaiLocalProvider{TItem}"/> class.
    /// </summary>
    protected AbstractAnimeKaiLocalProvider(ILogger logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Anime Kai & Fan-Edits (Local NFO)";

    /// <inheritdoc />
    public int Order => IsAnimeMultiSourceActive(null) ? 100 : 0;

    internal static bool IsAnimeMultiSourceInstalled() =>
        AppDomain.CurrentDomain.GetAssemblies().Any(a =>
        {
            var name = a.GetName().Name;
            return !string.IsNullOrEmpty(name) && name.Contains("AnimeMultiSource", StringComparison.OrdinalIgnoreCase);
        });

    internal static bool IsFanEditPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (path.Contains("One Pace", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("OnePace", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("Naruto Kai", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("NarutoKai", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("Bleach Kai", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("BleachKai", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("[Arc ", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("[The Perfect Run]", StringComparison.OrdinalIgnoreCase));

    internal static bool IsAnimeMultiSourceActive(string? path)
    {
        var prefer = Configuration.PluginConfigurationDefaults.PreferAnimeMultiSource(Plugin.Instance?.Configuration);
        return prefer && !IsFanEditPath(path) && IsAnimeMultiSourceInstalled();
    }

    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
    {
        var nfoPath = AnimeKaiNfoReader.ResolveNfoPath(item.Path, typeof(TItem));
        return nfoPath != null && File.GetLastWriteTimeUtc(nfoPath) > item.DateLastSaved;
    }

    /// <inheritdoc />
    public Task<MetadataResult<TItem>> GetMetadata(ItemInfo info, IDirectoryService directoryService, CancellationToken cancellationToken)
    {
        var result = new MetadataResult<TItem>();
        var nfoPath = AnimeKaiNfoReader.ResolveNfoPath(info.Path, typeof(TItem));
        if (string.IsNullOrWhiteSpace(nfoPath))
        {
            return Task.FromResult(result);
        }

        try
        {
            var item = new TItem();
            if (AnimeKaiNfoReader.ApplyNfoToItem(item, nfoPath))
            {
                if (IsAnimeMultiSourceActive(info.Path))
                {
                    // Yield primary metadata fields to AnimeMultiSource; only pass ProviderIds as helpful lookup hints without locking.
                    var hinted = new TItem();
                    foreach (var kv in item.ProviderIds)
                    {
                        hinted.ProviderIds[kv.Key] = kv.Value;
                    }
                    hinted.IsLocked = false;
                    result.Item = hinted;
                    result.HasMetadata = hinted.ProviderIds.Count > 0;
                }
                else
                {
                    result.Item = item;
                    result.HasMetadata = true;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AnimeKai LocalNFO: Failed to parse NFO at {Path}", nfoPath);
        }

        return Task.FromResult(result);
    }
}

/// <summary>
/// Local metadata provider for AnimeKai Series (tvshow.nfo).
/// </summary>
public sealed class AnimeKaiLocalSeriesProvider : AbstractAnimeKaiLocalProvider<Series>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeKaiLocalSeriesProvider"/> class.
    /// </summary>
    public AnimeKaiLocalSeriesProvider(ILogger<AnimeKaiLocalSeriesProvider> logger) : base(logger) { }
}

/// <summary>
/// Local metadata provider for AnimeKai Seasons (season.nfo).
/// </summary>
public sealed class AnimeKaiLocalSeasonProvider : AbstractAnimeKaiLocalProvider<Season>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeKaiLocalSeasonProvider"/> class.
    /// </summary>
    public AnimeKaiLocalSeasonProvider(ILogger<AnimeKaiLocalSeasonProvider> logger) : base(logger) { }
}

/// <summary>
/// Local metadata provider for AnimeKai Episodes (episode.nfo).
/// </summary>
public sealed class AnimeKaiLocalEpisodeProvider : AbstractAnimeKaiLocalProvider<Episode>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeKaiLocalEpisodeProvider"/> class.
    /// </summary>
    public AnimeKaiLocalEpisodeProvider(ILogger<AnimeKaiLocalEpisodeProvider> logger) : base(logger) { }
}

/// <summary>
/// Local metadata provider for AnimeKai Movies (movie.nfo).
/// </summary>
public sealed class AnimeKaiLocalMovieProvider : AbstractAnimeKaiLocalProvider<Movie>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeKaiLocalMovieProvider"/> class.
    /// </summary>
    public AnimeKaiLocalMovieProvider(ILogger<AnimeKaiLocalMovieProvider> logger) : base(logger) { }
}
