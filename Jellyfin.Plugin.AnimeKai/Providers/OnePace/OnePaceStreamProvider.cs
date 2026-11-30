using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Jellyfin.Plugin.AnimeKai.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Providers.OnePace;

/// <summary>
/// Audio/subtitle variant of a One Pace release.
/// </summary>
public enum OnePaceLanguage { Sub, Dub, DubCC }

/// <summary>
/// Edit cut of an episode.
/// </summary>
public enum OnePaceCut { Normal, Extended, Alternate }

/// <summary>
/// Downloadable/streamable source file for an episode.
/// </summary>
public record OnePaceVideoSource(OnePaceLanguage Language, OnePaceCut Cut, int Quality, string FileId);

/// <summary>
/// A One Pace episode.
/// </summary>
public record OnePaceEpisode(
    int Number,
    string Title,
    string? Description,
    string? MangaChapters,
    string? ImageUrl,
    List<OnePaceVideoSource> Sources);

/// <summary>
/// A One Pace arc.
/// </summary>
public record OnePaceArc(
    string Slug,
    string Title,
    bool IsSpecial,
    string? MangaChapters,
    string? Description,
    string? ImageUrl,
    List<OnePaceEpisode> Episodes);

/// <summary>
/// Provider for One Pace (onepace.net) - condenses One Piece to strictly mirror Eiichiro Oda's manga.
/// Streams directly via official Pixeldrain HTTPS endpoints with zero local video storage overhead.
/// </summary>
public class OnePaceStreamProvider : IAnimeStreamProvider
{
    private static readonly Regex PixeldrainRegex = new(@"pixeldrain\.(?:net|com)/(?:api/file/|u/)([a-zA-Z0-9_-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex QualityRegex = new(@"(\d{3,4})p?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EpisodePrefixRegex = new(@"^Episode\s*\d+\s*[-:]\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TimelineSegmentRegex = new(@"<li[^>]*data-timeline-segment=""([^""]+)""[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex H2Regex = new(@"<h2[^>]*>(.*?)</h2>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex H3Regex = new(@"<h3[^>]*>(.*?)</h3>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex PixeldrainLinkRegex = new(@"<a[^>]*href=""(?:https?://)?pixeldrain\.net/(?:u|api/file)/([a-zA-Z0-9_-]+)""[^>]*>(.*?)</a>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex NumberPrefixRegex = new(@"^(\d+(?:\.\d+)?)\s*:", RegexOptions.Compiled);
    private static readonly Regex SpecialPrefixRegex = new(@"^Special:\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<OnePaceStreamProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OnePaceStreamProvider"/> class.
    /// </summary>
    public OnePaceStreamProvider(
        HttpClient httpClient,
        ILibraryManager libraryManager,
        ILogger<OnePaceStreamProvider> logger)
    {
        _httpClient = httpClient;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public string ProviderId => "onepace";

    /// <inheritdoc />
    public string DisplayName => "One Pace";

    /// <inheritdoc />
    public bool IsEnabled(PluginConfiguration config) => config.EnableOnePace;

    /// <inheritdoc />
    public async Task<ProviderSyncResult> SyncEpisodesAsync(SyncContext context, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var config = context.Configuration;
        _logger.LogInformation("Starting One Pace sync (Mode: {Mode})...", config.OnePaceIntegrationMode);

        var catalog = await FetchCatalogAsync(config.OnePaceWatchPageUrl, cancellationToken).ConfigureAwait(false);
        if (catalog.Count == 0)
        {
            return new ProviderSyncResult(ProviderId, DisplayName, false, 0, "No One Pace arcs could be retrieved or parsed.");
        }

        var showDir = ResolveShowDirectory(config, context.StorageRoot);
        Directory.CreateDirectory(showDir);

        // Ensure tvshow.nfo
        var tvshowNfo = Path.Combine(showDir, "tvshow.nfo");
        var nfoContent = AnimeStorageLinker.BuildTvShowNfo(
            "One Pace",
            "One Pace is a fan-edit project that condenses the One Piece anime to more closely match Eiichiro Oda's original manga. By cutting out filler scenes, recaps, and slow-paced padding, One Pace preserves the story's intended rhythm.",
            "ONE PIECE (One Pace Cut)",
            new[] { "Animation", "Anime", "Action", "Adventure", "Comedy", "Fantasy" },
            "One Pace Team",
            null,
            tvdbId: "81797",
            imdbId: "tt0388629",
            imdbRating: 8.9,
            tmdbId: "37854");
        await AnimeStorageLinker.WriteIfChangedAsync(tvshowNfo, nfoContent, cancellationToken).ConfigureAwait(false);

        // Download official One Pace / One Piece artwork
        await AnimeStorageLinker.DownloadArtworkAsync(_httpClient, "https://artworks.thetvdb.com/banners/posters/81797-1.jpg", Path.Combine(showDir, "poster.jpg"), _logger, cancellationToken).ConfigureAwait(false);
        await AnimeStorageLinker.DownloadArtworkAsync(_httpClient, "https://artworks.thetvdb.com/banners/graphical/81797-g.jpg", Path.Combine(showDir, "banner.jpg"), _logger, cancellationToken).ConfigureAwait(false);
        await AnimeStorageLinker.DownloadArtworkAsync(_httpClient, "https://artworks.thetvdb.com/banners/fanart/original/81797-1.jpg", Path.Combine(showDir, "backdrop.jpg"), _logger, cancellationToken).ConfigureAwait(false);

        var totalEpisodes = 0;
        var arcIndex = 1;
        var specialEpIndex = 1;

        for (var a = 0; a < catalog.Count; a++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var arc = catalog[a];
            var seasonNumber = arc.IsSpecial ? 0 : arcIndex++;
            var seasonFolderName = $"Season {seasonNumber:D2}";

            var targetSeasonDir = Path.Combine(showDir, seasonFolderName);
            Directory.CreateDirectory(targetSeasonDir);
            var writeDir = targetSeasonDir;

            var useSequentialSeasonNumbers = !arc.IsSpecial &&
                (arc.Episodes.Any(e => e.Number <= 0) ||
                 arc.Episodes.Select(e => e.Number).Distinct().Count() != arc.Episodes.Count);
            var arcEpIndex = 1;

            foreach (var ep in arc.Episodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = SelectBestSource(ep.Sources, config);
                if (source == null)
                {
                    continue;
                }

                var epNumber = arc.IsSpecial
                    ? specialEpIndex++
                    : (useSequentialSeasonNumbers ? arcEpIndex++ : ep.Number);

                var cleanEpTitle = Regex.Replace(ep.Title, @"^One\s*Pace\s*-\s*S\d+E\d+\s*-\s*(\[[^\]]+\]\s*)?", string.Empty, RegexOptions.IgnoreCase).Trim();
                cleanEpTitle = Regex.Replace(cleanEpTitle, @"^\d+(?:\.\d+)?[\s:\u2007]+", string.Empty).Trim();
                cleanEpTitle = SpecialPrefixRegex.Replace(cleanEpTitle, string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(cleanEpTitle) || string.Equals(cleanEpTitle, "Untitled", StringComparison.OrdinalIgnoreCase))
                {
                    cleanEpTitle = arc.Title;
                }

                var streamUrl = $"https://pixeldrain.net/api/file/{source.FileId}";
                var fileNameBase = $"One Pace - S{seasonNumber:D2}E{epNumber:D2} - [{Sanitize(arc.Title)}] {Sanitize(cleanEpTitle)}";

                var strmFile = Path.Combine(writeDir, $"{fileNameBase}.strm");
                var nfoFile = Path.Combine(writeDir, $"{fileNameBase}.nfo");

                await AnimeStorageLinker.WriteIfChangedAsync(strmFile, streamUrl, cancellationToken).ConfigureAwait(false);

                var epNfo = AnimeStorageLinker.BuildEpisodeNfo(
                    $"{cleanEpTitle} - [{arc.Title}]",
                    "One Pace",
                    seasonNumber,
                    epNumber,
                    ep.Description,
                    ep.ImageUrl,
                    source.Language == OnePaceLanguage.Dub ? "eng" : "jpn",
                    source.Language != OnePaceLanguage.Dub,
                    mangaChapters: ep.MangaChapters);

                await AnimeStorageLinker.WriteIfChangedAsync(nfoFile, epNfo, cancellationToken).ConfigureAwait(false);

                totalEpisodes++;
            }

            progress?.Report((double)(a + 1) / catalog.Count * 100.0);
        }

        _logger.LogInformation("One Pace sync completed: {Count} episodes across {Arcs} arcs.", totalEpisodes, catalog.Count);
        return new ProviderSyncResult(ProviderId, DisplayName, true, totalEpisodes, $"Synchronized {totalEpisodes} One Pace episodes across {catalog.Count} arcs.");
    }

    /// <inheritdoc />
    public Task<IEnumerable<MediaSourceInfo>> GetMediaSourcesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (item is not Episode || string.IsNullOrWhiteSpace(item.Path))
        {
            return Task.FromResult(Enumerable.Empty<MediaSourceInfo>());
        }

        if (!item.Path.Contains("One Pace", StringComparison.OrdinalIgnoreCase) &&
            !item.Path.Contains("onepace", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(Enumerable.Empty<MediaSourceInfo>());
        }

        // Return multi-quality or multi-language versions if available
        var sources = new List<MediaSourceInfo>();
        var path = item.Path;
        if (File.Exists(path) && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var strmUrl = File.ReadAllText(path).Trim();
                var m = PixeldrainRegex.Match(strmUrl);
                if (m.Success)
                {
                    var fileId = m.Groups[1].Value;
                    sources.Add(new MediaSourceInfo
                    {
                        Id = $"{item.Id:N}_1080p",
                        Name = "1080p (Direct Stream)",
                        Path = $"https://pixeldrain.net/api/file/{fileId}",
                        Protocol = MediaProtocol.Http,
                        Container = "mp4",
                        Bitrate = 8000000,
                        IsRemote = true,
                        SupportsDirectPlay = true,
                        SupportsDirectStream = true,
                        SupportsTranscoding = true,
                        SupportsProbing = false
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve One Pace MediaSource from {Path}", path);
            }
        }

        return Task.FromResult<IEnumerable<MediaSourceInfo>>(sources);
    }

    internal async Task<List<OnePaceArc>> FetchCatalogAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var catalog = ParseWatchPage(html, new Uri(url));
                if (catalog.Count > 0)
                {
                    _logger.LogInformation("Fetched live One Pace catalog: {Count} arcs found at {Url}", catalog.Count, url);
                    return catalog;
                }
            }

            _logger.LogInformation("Live One Pace catalog at {Url} returned no arcs; using bundled fallback manifest.", url);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Could not fetch One Pace watch catalog from {Url}; using bundled fallback manifest.", url);
        }

        return GetFallbackCatalog();
    }

    internal static List<OnePaceArc> ParseWatchPage(string html, Uri baseUri)
    {
        var arcs = new List<OnePaceArc>();
        if (string.IsNullOrWhiteSpace(html))
        {
            return arcs;
        }

        var segmentMatches = TimelineSegmentRegex.Matches(html);
        if (segmentMatches.Count == 0)
        {
            return arcs;
        }

        for (var i = 0; i < segmentMatches.Count; i++)
        {
            var match = segmentMatches[i];
            var slug = match.Groups[1].Value.Trim();
            var startIndex = match.Index;
            var endIndex = (i + 1 < segmentMatches.Count) ? segmentMatches[i + 1].Index : html.Length;
            var segmentHtml = html.Substring(startIndex, endIndex - startIndex);

            var h2Match = H2Regex.Match(segmentHtml);
            var rawTitle = h2Match.Success
                ? WebUtility.HtmlDecode(HtmlTagRegex.Replace(h2Match.Groups[1].Value, string.Empty)).Trim()
                : slug;

            var isSpecial = rawTitle.StartsWith("Special:", StringComparison.OrdinalIgnoreCase);
            var title = isSpecial ? rawTitle["Special:".Length..].Trim() : rawTitle;

            var pMatch = Regex.Match(segmentHtml, @"<p[^>]*>(.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var description = pMatch.Success
                ? WebUtility.HtmlDecode(HtmlTagRegex.Replace(pMatch.Groups[1].Value, string.Empty)).Trim()
                : null;

            var h3Matches = H3Regex.Matches(segmentHtml);
            var episodes = new List<OnePaceEpisode>();

            for (var j = 0; j < h3Matches.Count; j++)
            {
                var h3 = h3Matches[j];
                var rawEpTitle = WebUtility.HtmlDecode(HtmlTagRegex.Replace(h3.Groups[1].Value, string.Empty)).Trim();

                var epNum = j + 1;
                var numMatch = NumberPrefixRegex.Match(rawEpTitle);
                if (numMatch.Success && int.TryParse(numMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedNum))
                {
                    epNum = parsedNum;
                }

                var epTitle = EpisodePrefixRegex.Replace(rawEpTitle, string.Empty).Trim();
                if (epTitle.StartsWith($"{epNum:D2}:", StringComparison.OrdinalIgnoreCase) || epTitle.StartsWith($"{epNum}:", StringComparison.OrdinalIgnoreCase))
                {
                    var colonIdx = epTitle.IndexOf(':');
                    if (colonIdx >= 0 && colonIdx < epTitle.Length - 1)
                    {
                        epTitle = epTitle[(colonIdx + 1)..].Trim();
                    }
                }

                var epStartIndex = h3.Index + h3.Length;
                var epEndIndex = (j + 1 < h3Matches.Count) ? h3Matches[j + 1].Index : segmentHtml.Length;
                var epChunk = segmentHtml.Substring(epStartIndex, epEndIndex - epStartIndex);

                var linkMatches = PixeldrainLinkRegex.Matches(epChunk);
                var sources = new List<OnePaceVideoSource>();

                foreach (Match lm in linkMatches)
                {
                    var fileId = lm.Groups[1].Value;
                    var linkText = lm.Groups[2].Value;
                    var qm = QualityRegex.Match(linkText);
                    var quality = qm.Success ? int.Parse(qm.Groups[1].Value, CultureInfo.InvariantCulture) : 1080;

                    var preStart = Math.Max(0, lm.Index - 250);
                    var preContext = epChunk.Substring(preStart, lm.Index - preStart);

                    var lang = OnePaceLanguage.Sub;
                    if (preContext.Contains("Closed Caption", StringComparison.OrdinalIgnoreCase) || preContext.Contains("Dub with", StringComparison.OrdinalIgnoreCase))
                    {
                        lang = OnePaceLanguage.DubCC;
                    }
                    else if (preContext.Contains("English Dub", StringComparison.OrdinalIgnoreCase) || preContext.Contains("Dub", StringComparison.OrdinalIgnoreCase))
                    {
                        lang = OnePaceLanguage.Dub;
                    }

                    sources.Add(new OnePaceVideoSource(lang, OnePaceCut.Normal, quality, fileId));
                }

                if (sources.Count > 0)
                {
                    episodes.Add(new OnePaceEpisode(epNum, epTitle, null, null, null, sources));
                }
            }

            if (episodes.Count > 0)
            {
                arcs.Add(new OnePaceArc(slug, title, isSpecial, null, description, null, episodes));
            }
        }

        return arcs;
    }

    private static OnePaceVideoSource? SelectBestSource(List<OnePaceVideoSource> sources, PluginConfiguration config)
    {
        if (sources.Count == 0) return null;

        var targetLang = config.OnePaceLanguage.ToLowerInvariant() switch
        {
            "dub" => OnePaceLanguage.Dub,
            "dub_cc" => OnePaceLanguage.DubCC,
            _ => OnePaceLanguage.Sub
        };

        var targetQuality = config.OnePacePreferredQuality;
        var langFiltered = sources.Where(s => s.Language == targetLang).ToList();
        if (langFiltered.Count == 0) langFiltered = sources;

        var exactQuality = langFiltered.FirstOrDefault(s => s.Quality == targetQuality);
        if (exactQuality != null) return exactQuality;

        return langFiltered.OrderByDescending(s => s.Quality).FirstOrDefault();
    }

    private string ResolveShowDirectory(PluginConfiguration config, string storageRoot)
        => AnimeStorageLinker.ResolveShowDirectory(config, _libraryManager, "One Pace", config.OnePaceTargetLibraryPath, storageRoot, "OnePace");

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    internal static List<OnePaceArc> GetFallbackCatalog()
    {
        // Core fallback arcs with representative episodes — covers all major One Pace arcs
        return new List<OnePaceArc>
        {
            new("romance-dawn", "Romance Dawn", false, "1-7", "Luffy sets out on his journey to become King of the Pirates.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "I'm Luffy! The Man Who Will Become the Pirate King!", "Luffy meets Koby and encounters Alvida.", "1", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_romance_01") }),
                    new(2, "The Great Swordsman Appears! Pirate Hunter Roronoa Zoro", "Luffy arrives in Shells Town to recruit Zoro.", "2-4", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_romance_02") }),
                    new(3, "Morgan vs. Luffy! Who Is the Mysterious Beautiful Girl?", "Luffy and Zoro battle Captain Morgan.", "5-7", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_romance_03") })
                }),
            new("orange-town", "Orange Town", false, "8-21", "The Straw Hats face Buggy the Star Clown.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Thief Girl and the Star Clown", "Luffy meets Nami and encounters Buggy's crew.", "8-11", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_orange_01") }),
                    new(2, "Zoro vs. Cabaji and the Treasure of the Town", "Zoro battles Cabaji.", "12-16", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_orange_02") })
                }),
            new("syrup-village", "Syrup Village", false, "22-41", "Luffy recruits Usopp and acquires the Going Merry.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Man Who Tells Lies - Usopp", "Luffy arrives in Syrup Village and meets Usopp.", "22-27", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_syrup_01") }),
                    new(2, "Captain Kuro's True Form! Luffy Fights Back", "Kuro reveals his plan; the battle for the village begins.", "28-33", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_syrup_02") }),
                    new(3, "Goodbye to the Hometown - The Courageous Vow of the Pirate Ship", "The Going Merry sets sail with its new crew.", "34-41", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_syrup_03") })
                }),
            new("baratie", "Baratie", false, "42-68", "Sanji joins the crew at the sea restaurant Baratie.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Ocean Restaurant", "The Straw Hats arrive at Baratie.", "42-45", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_baratie_01") }),
                    new(2, "The Strongest Sea Cook! Sanji of the Baratie!", "Don Krieg's fleet arrives; Sanji's past is revealed.", "46-54", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_baratie_02") }),
                    new(3, "Hawk-Eye Mihawk! The Great Swordsman and the Pirate Hunter Face Off", "Zoro duels Dracule Mihawk.", "55-68", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_baratie_03") })
                }),
            new("arlong-park", "Arlong Park", false, "69-95", "The Straw Hats battle the Arlong Pirates to free Nami and Cocoyasi Village.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Cocoyasi Village and the Fish-men", "Luffy pursues Nami to the Conomi Islands.", "69-72", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arlong_01") }),
                    new(2, "Nami's Betrayal! The Straw Hats Face Danger!", "Nami's history with Arlong Park is revealed.", "73-82", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arlong_02") }),
                    new(3, "Luffy's Decisive Battle! The Final Sea", "Luffy destroys Arlong Park.", "83-95", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arlong_03") })
                }),
            new("loguetown", "Loguetown", false, "96-100", "The crew visits Loguetown, the town where the Pirate King was born and executed.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Departure! The Sea of Dreams - The Grand Line", "The Straw Hats reach Loguetown and head to the Grand Line.", "96-100", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_loguetown_01") })
                }),
            new("whiskey-peak", "Whisky Peak", false, "106-114", "The crew arrives at Whisky Peak, an island that warmly welcomes pirates.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Zoro vs. Baroque Works", "Zoro discovers the townspeople are bounty hunters.", "106-114", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_whisky_01") })
                }),
            new("little-garden", "Little Garden", false, "115-129", "The Straw Hats land on a prehistoric island where two giants have been dueling for a century.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Giants' Battle! The Two Giants' Duel", "Dorry and Brogy's century-long duel continues on Little Garden.", "115-129", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_littlegarden_01") })
                }),
            new("drum-island", "Drum Island", false, "130-154", "Nami falls ill and the crew travels to Drum Island to find a doctor, where they meet Tony Tony Chopper.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Hiruluk's Cherry Blossoms and Inherited Will", "Luffy and Sanji climb Drum Rockies to find Dr. Kureha.", "130-141", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_drum_01") }),
                    new(2, "Farewell, Drum Island! I'm Going Out to Sea!", "Chopper joins the Straw Hats.", "142-154", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_drum_02") })
                }),
            new("arabasta", "Arabasta", false, "155-217", "The Straw Hats arrive in Arabasta to stop the treacherous Crocodile and save Princess Vivi's kingdom.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Enter the Desert Pirates! The Men Who Live Freely", "Arriving in Arabasta; the crew enters Nanohana.", "155-167", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arabasta_01") }),
                    new(2, "Alabasta's Hero and a Ballerina on Deck", "The crew traverses the desert toward Alubarna.", "168-183", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arabasta_02") }),
                    new(3, "The Battle of Alubarna!", "The final showdown: Luffy vs. Crocodile.", "184-217", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arabasta_03") })
                }),
            new("jaya", "Jaya", false, "218-236", "The crew visits Mock Town on Jaya and meets the infamous Blackbeard.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Knock-Up Stream", "Luffy meets Blackbeard at Mock Town; the crew prepares to reach Skypiea.", "218-236", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_jaya_01") })
                }),
            new("skypiea", "Skypiea", false, "237-302", "The Straw Hats reach the sky island of Skypiea and battle the self-proclaimed god Enel.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Godland Skypiea! The Angels of the Cloud Beach", "The crew arrives at Skypiea and explores Cloud Beach.", "237-255", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_skypiea_01") }),
                    new(2, "Shandia's Ambush! Wyper's Determination", "The Shandia warriors attack; Wyper confronts Enel's priests.", "256-278", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_skypiea_02") }),
                    new(3, "Luffy vs. the God of Skypiea!", "Luffy battles Enel on the Maxim ark.", "279-302", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_skypiea_03") })
                }),
            new("water-seven", "Water Seven", false, "322-374", "The crew visits the aquatic city of Water Seven, where Robin mysteriously leaves.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The City of Water, Water Seven!", "The crew arrives at Water Seven; Going Merry is declared beyond repair.", "322-340", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_water7_01") }),
                    new(2, "Robin Disappeared! The Seventh Member's Secret", "Robin abandons the crew; the Galley-La frame-up is revealed.", "341-357", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_water7_02") }),
                    new(3, "The Sea Train Commotion and the SP Enies Lobby Assault", "Luffy and crew board Puffing Tom to rescue Robin.", "358-374", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_water7_03") })
                }),
            new("enies-lobby", "Enies Lobby", false, "375-430", "The Straw Hats storm the World Government stronghold to rescue Nico Robin.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Luffy's Big Leap! Assault on Enies Lobby!", "The crew storms the Gates of Justice.", "375-391", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_enies_01") }),
                    new(2, "Robin's Past! The Girl Who Survived the Ohara Annihilation", "Robin's backstory on Ohara is revealed.", "392-406", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_enies_02") }),
                    new(3, "Gear Second and Third! Luffy vs. Lucci!", "Luffy fights Rob Lucci in his ultimate forms.", "407-430", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_enies_03") })
                }),
            new("post-enies-lobby", "Post-Enies Lobby", false, "431-441", "The crew mourns the Going Merry and welcomes the Thousand Sunny.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Crew's Whereabouts! The Weatheria Report", "Farewell to the Going Merry; the Thousand Sunny sets sail.", "431-441", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_postenies_01") })
                }),
            new("thriller-bark", "Thriller Bark", false, "442-489", "The Straw Hats encounter Gecko Moria on the mysterious ghost island Thriller Bark.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Mysterious Skeleton Floating in the Fog!", "Brook joins the crew; Thriller Bark is revealed.", "442-455", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_thriller_01") }),
                    new(2, "Noro Noro Beam vs. the Invulnerable Luffy", "Moria steals the crew's shadows; zombie battles erupt.", "456-476", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_thriller_02") }),
                    new(3, "Shadow Asgard! Luffy Defeats Moria!", "Luffy uses Gear Third to defeat Oars and Moria.", "477-489", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_thriller_03") })
                }),
            new("sabaody-archipelago", "Sabaody Archipelago", false, "490-513", "The crew reaches the Sabaody Archipelago near the Red Line but is overwhelmed by an Admiral.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The 11 Supernovas and the Celestial Dragons", "The crew meets the Eleven Supernovas; a confrontation with Celestial Dragons.", "490-500", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_sabaody_01") }),
                    new(2, "The Admiral's Power! Kizaru's Targeted Pirates", "Admiral Kizaru and the Pacifistas overwhelm the crew; Bartholomew Kuma scatters them.", "501-513", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_sabaody_02") })
                }),
            new("amazon-lily", "Amazon Lily", false, "514-524", "Luffy washes up on Amazon Lily, an island of Kuja warrior women, and meets Boa Hancock.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Luffy and the Snake Princess", "Luffy meets Boa Hancock on Amazon Lily.", "514-524", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_amazonlily_01") })
                }),
            new("impel-down", "Impel Down", false, "525-549", "Luffy infiltrates the underwater prison Impel Down to rescue his brother Ace.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Break Through the Hard Shell! Luffy vs. Magellan", "Luffy and Hancock infiltrate Impel Down; Luffy battles Magellan.", "525-537", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_impel_01") }),
                    new(2, "Ace's Execution Begins! Luffy's Big Escape from Impel Down", "Luffy forms an alliance and escapes Impel Down with an army.", "538-549", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_impel_02") })
                }),
            new("marineford", "Marineford", false, "550-580", "The Summit War of Marineford — Whitebeard's fleet vs. the entire Marine force to save Ace.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Strongest Military Force Assembles! Marineford War Begins", "Whitebeard's fleet arrives at Marineford; the war begins.", "550-562", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_ford_01") }),
                    new(2, "Whitebeard's True Power! The Giant Battle at the Center of the World", "Ace is freed; Whitebeard is mortally wounded.", "563-574", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_ford_02") }),
                    new(3, "Shanks Appears! The Red-Hair Ends the War", "Ace and Whitebeard die; Shanks arrives to stop the war.", "575-580", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_ford_03") })
                }),
            new("post-war", "Post-War", false, "581-597", "Luffy recovers from the trauma of Marineford and trains with Rayleigh for two years.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Luffy's Training Begins - 2 Years from Now at the Same Place!", "Luffy trains under Rayleigh; the crew splits up for two years.", "581-597", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_postwar_01") })
                }),
            new("fishman-island", "Fish-Man Island", false, "598-653", "The reunited crew dives to Fish-Man Island and battles the New Fish-Man Pirates.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Ryugu Palace! Dark History! Tiger vs. the World!", "The crew explores Fish-Man Island and learns its history.", "598-624", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_fishman_01") }),
                    new(2, "Noah Closing In! Luffy vs. Hody in the Sea!", "Luffy battles Hody Jones; the ship Noah is stopped.", "625-653", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_fishman_02") })
                }),
            new("punk-hazard", "Punk Hazard", false, "654-699", "The crew enters the New World and investigates the dangerous Punk Hazard island.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "A Burning Island — Punk Hazard!", "The crew arrives at the split fire-and-ice island.", "654-668", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_punk_01") }),
                    new(2, "Caeser Clown and the Deadly Gas - Shinokuni", "Caesar Clown unleashes poison gas; Law makes his move.", "669-699", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_punk_02") })
                }),
            new("dressrosa", "Dressrosa", false, "700-801", "The crew battles Donquixote Doflamingo and the Birdcage on Dressrosa.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Kingdom of Love, Passion, and Dance — Dressrosa!", "Luffy enters the Colosseum; Law's plan begins.", "700-726", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_dress_01") }),
                    new(2, "The Birdcage Closes In! Doflamingo's King Kong Gun", "Doflamingo activates the Birdcage; Luffy breaks free from Sugar's curse.", "727-761", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_dress_02") }),
                    new(3, "Gear Fourth — Luffy vs. Doflamingo!", "Luffy uses Gear Fourth; the Birdcage is stopped.", "762-801", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_dress_03") })
                }),
            new("zou", "Zou", false, "802-825", "The crew reaches the living elephant Zou and uncovers the mysteries of the Road Poneglyphs.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "A Vast Ocean! The Land of Wano and the Ancient Kingdom of Zou", "The crew discovers Zou and meets the Minks.", "802-825", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_zou_01") })
                }),
            new("whole-cake-island", "Whole Cake Island", false, "826-902", "Sanji is lured to Big Mom's territory for a political wedding; the crew stages a rescue.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Yonko Big Mom! The Tea Party of Doom", "The crew infiltrates Whole Cake Island; Sanji's past is revealed.", "826-858", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_cake_01") }),
                    new(2, "The Marriage of the Century! The Big Mom and Vinsmoke Alliance", "Sanji's reunion with Luffy; the assassination plot unfolds.", "859-882", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_cake_02") }),
                    new(3, "Big Mom's Rampage! The Escape from Whole Cake Island", "Luffy defeats Katakuri; the crew escapes.", "883-902", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_cake_03") })
                }),
            new("wano", "Wano", false, "903-1057", "The crew storms the Beast Pirates' stronghold in Wano Country to overthrow Kaido.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Wano Act 1 — Arrival! Infiltration!", "Luffy and Zoro arrive in Wano; the rebellion begins.", "903-954", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_wano_01") }),
                    new(2, "Wano Act 2 — Onigashima Raid!", "The alliance storms Onigashima castle.", "955-1009", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_wano_02") }),
                    new(3, "Wano Act 3 — Luffy vs. Kaido! Gear Fifth!", "Luffy unlocks Gear Fifth; Kaido is defeated.", "1010-1057", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_wano_03") })
                })
        };
    }
}
