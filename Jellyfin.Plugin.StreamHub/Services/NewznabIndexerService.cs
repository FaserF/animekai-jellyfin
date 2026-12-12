using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Jellyfin.Plugin.StreamHub.Providers.Movies;
using MediathekView.Api.External;
using MediathekView.Api.Models;
using MediathekView.Api.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Newznab-compatible search indexer and synthetic NZB generator for Prowlarr, Sonarr, and Radarr.
/// </summary>
public class NewznabIndexerService
{
    private static readonly ConcurrentDictionary<string, string> ExternalTitleCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> ExternalYearCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, List<ConsumetSearchItem> Items)> SearchCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, ConsumetAnimeInfo Info)> InfoCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _httpClient;
    private readonly MovieTvConsumetClient? _movieTvClient;
    private readonly IMediathekViewApiClient? _mediathekClient;
    private readonly StreamRequestService? _requestService;
    private readonly AniListCatalog? _aniListCatalog;
    private readonly TmdbCatalog? _tmdbCatalog;
    private readonly ILogger<NewznabIndexerService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="NewznabIndexerService"/> class.
    /// </summary>
    public NewznabIndexerService(
        HttpClient httpClient,
        ILogger<NewznabIndexerService> logger,
        MovieTvConsumetClient? movieTvClient = null,
        IMediathekViewApiClient? mediathekClient = null,
        StreamRequestService? requestService = null,
        AniListCatalog? aniListCatalog = null,
        TmdbCatalog? tmdbCatalog = null)
    {
        _httpClient = httpClient;
        _logger = logger;
        _movieTvClient = movieTvClient;
        _mediathekClient = mediathekClient;
        _requestService = requestService;
        _aniListCatalog = aniListCatalog;
        _tmdbCatalog = tmdbCatalog;
    }

    /// <summary>
    /// Builds the Newznab capabilities XML (?t=caps).
    /// </summary>
    public string BuildCapsXml()
    {
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement("caps",
                new XElement("server",
                    new XAttribute("version", "1.0"),
                    new XAttribute("title", "StreamHub"),
                    new XAttribute("strapline", "StreamHub Multi-Platform Indexer (AnimeKai, Live-Action, Mediathek)")),
                new XElement("limits", new XAttribute("max", "100"), new XAttribute("default", "50")),
                new XElement("searching",
                    new XElement("search", new XAttribute("available", "yes"), new XAttribute("supportedParams", "q")),
                    new XElement("tv-search", new XAttribute("available", "yes"), new XAttribute("supportedParams", "q,tvdbid,imdbid,tmdbid,season,ep")),
                    new XElement("movie-search", new XAttribute("available", "yes"), new XAttribute("supportedParams", "q,imdbid,tmdbid"))),
                new XElement("categories",
                    new XElement("category", new XAttribute("id", "2000"), new XAttribute("name", "Movies"),
                        new XElement("subcat", new XAttribute("id", "2040"), new XAttribute("name", "Movies/HD"))),
                    new XElement("category", new XAttribute("id", "5000"), new XAttribute("name", "TV"),
                        new XElement("subcat", new XAttribute("id", "5040"), new XAttribute("name", "TV/HD")),
                        new XElement("subcat", new XAttribute("id", "5070"), new XAttribute("name", "TV/Anime"))))));

        return doc.Declaration + Environment.NewLine + doc;
    }

    /// <summary>
    /// Executes a Newznab search (?t=search|tvsearch|movie) across Consumet and fan-edit catalogs.
    /// </summary>
    public async Task<string> SearchAsync(
        string mode,
        string? query,
        string? tvdbId,
        string? imdbId,
        string? tmdbId,
        int? season,
        int? episode,
        string requestBaseUrl,
        string apiKey,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var resolvedQuery = query;
        if (string.IsNullOrWhiteSpace(resolvedQuery))
        {
            resolvedQuery = await ResolveTitleFromExternalIdAsync(tvdbId, imdbId, tmdbId, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(mode, "movie", StringComparison.OrdinalIgnoreCase))
        {
            // Populate ExternalYearCache even when Radarr passes q=... alongside tmdbid/imdbid
            await ResolveTitleFromExternalIdAsync(tvdbId, imdbId, tmdbId, cancellationToken).ConfigureAwait(false);
        }
        var resolvedYear = GetCachedExternalYear(tvdbId, imdbId, tmdbId);

        var items = new List<XElement>();
        var isMovie = string.Equals(mode, "movie", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(resolvedQuery))
        {
            // Blank RSS / indexer test query from Prowlarr, Sonarr, or Radarr:
            // return category-matching probe items so validation and RSS checks succeed without false grabs.
            var probeCategories = isMovie
                ? new[] { "2040" }
                : string.Equals(mode, "tvsearch", StringComparison.OrdinalIgnoreCase)
                    ? new[] { "5070" }
                    : new[] { "5070", "2040" };

            foreach (var cat in probeCategories)
            {
                var probeMovie = cat == "2040";
                var token = EncodeToken(new NzbPayloadToken(
                    "consumet",
                    config.ConsumetProvider,
                    "probe",
                    "AnimeKai Feed Probe",
                    "probe",
                    1,
                    1,
                    tmdbId,
                    tvdbId,
                    imdbId,
                    probeMovie));
                var releaseTitle = probeMovie
                    ? "[AnimeKai] AnimeKai Newznab Movie Feed Ready (2026) [1080p][WEB-DL][Dual-Audio][Multi-Sub]"
                    : "[AnimeKai] AnimeKai Newznab Anime Feed Ready - S01E01 [1080p][WEB-DL][Dual-Audio][Multi-Sub]";
                var downloadUrl = $"{requestBaseUrl.TrimEnd('/')}/AnimeKai/Newznab?t=get&id={Uri.EscapeDataString(token)}&apikey={Uri.EscapeDataString(apiKey)}";
                items.Add(BuildRssItem(releaseTitle, downloadUrl, token, cat, 1, 1, tvdbId, imdbId, tmdbId));
            }
        }
        else
        {
            // Prefer native zero-proxy Direct Anime (AniList) & Direct Movies/TV (TMDB) providers first.
            var directItems = await DirectArrHelper.SearchDirectNewznabItemsAsync(
                isMovie, resolvedQuery ?? string.Empty, tvdbId, imdbId, tmdbId, season, episode,
                requestBaseUrl, apiKey, config, _aniListCatalog, _tmdbCatalog, BuildRssItem, _logger, cancellationToken).ConfigureAwait(false);
            items.AddRange(directItems);

            using var animeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            animeCts.CancelAfter(TimeSpan.FromSeconds(25));
            var animeTask = Task.Run(async () =>
            {
                if (string.IsNullOrWhiteSpace(config.ConsumetApiUrl) || string.IsNullOrWhiteSpace(resolvedQuery))
                {
                    return Array.Empty<(ConsumetSearchItem show, ConsumetAnimeInfo? info)>();
                }
                try
                {
                    var rawResults = await SearchConsumetAsync(resolvedQuery, config, animeCts.Token).ConfigureAwait(false);
                    var results = RankAndFilterConsumetResults(rawResults, resolvedQuery, season);
                    var infos = await Task.WhenAll(
                        results.Take(3).Select(async show =>
                        {
                            try
                            {
                                return (show, info: await FetchConsumetInfoAsync(show.Id, config, animeCts.Token).ConfigureAwait(false));
                            }
                            catch (Exception)
                            {
                                return (show, info: (ConsumetAnimeInfo?)null);
                            }
                        })
                    ).ConfigureAwait(false);
                    return infos;
                }
                catch (OperationCanceledException)
                {
                    return Array.Empty<(ConsumetSearchItem show, ConsumetAnimeInfo? info)>();
                }
            }, CancellationToken.None);

            var mtTask = Task.Run(async () =>
            {
                if (_movieTvClient == null || string.IsNullOrWhiteSpace(resolvedQuery) || !((isMovie && config.EnableMoviesProvider) || (!isMovie && config.EnableTvProvider)))
                {
                    return new List<(MovieSearchResult r, MovieMediaInfo? info)>();
                }

                using var mtCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                mtCts.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    var mtResults = await _movieTvClient.SearchAsync(config, resolvedQuery, cancellationToken: mtCts.Token).ConfigureAwait(false);
                    var filtered = mtResults
                        .Where(r => isMovie
                            ? !r.Type.Contains("TV", StringComparison.OrdinalIgnoreCase)
                            : r.Type.Contains("TV", StringComparison.OrdinalIgnoreCase))
                        .Take(3)
                        .ToList();
                    var mtInfos = await Task.WhenAll(
                        filtered.Select(async r => (r, info: await _movieTvClient.GetMediaInfoAsync(config, r.Id, r.Provider, mtCts.Token).ConfigureAwait(false)))
                    ).ConfigureAwait(false);
                    return mtInfos.ToList();
                }
                catch (OperationCanceledException)
                {
                    return new List<(MovieSearchResult r, MovieMediaInfo? info)>();
                }
            }, CancellationToken.None);

            await Task.WhenAll(animeTask, mtTask).ConfigureAwait(false);

            foreach (var (show, info) in await animeTask.ConfigureAwait(false))
            {
                if (info?.Episodes == null || info.Episodes.Count == 0)
                {
                    continue;
                }

                var matchedEps = episode.HasValue
                    ? info.Episodes.Where(e => e.Number == episode.Value).ToList()
                    : info.Episodes.Take(isMovie ? 1 : 5).ToList();

                var category = isMovie ? "2040" : "5070";
                var sNum = season ?? 1;
                if (!isMovie && !episode.HasValue && info.Episodes.Count > 1)
                {
                    var packToken = EncodeToken(new NzbPayloadToken(
                        "consumet",
                        config.ConsumetProvider,
                        show.Id,
                        show.Title,
                        info.Episodes[0].Id,
                        sNum,
                        0,
                        tmdbId,
                        tvdbId,
                        imdbId,
                        false));
                    var packTitle = $"[AnimeKai] {SanitizeTitle(show.Title)} - S{sNum:D2} [1080p][WEB-DL][Dual-Audio][Multi-Sub]";
                    var packUrl = $"{requestBaseUrl.TrimEnd('/')}/AnimeKai/Newznab?t=get&id={Uri.EscapeDataString(packToken)}&apikey={Uri.EscapeDataString(apiKey)}";
                    items.Add(BuildRssItem(packTitle, packUrl, packToken, category, sNum, 1, tvdbId, imdbId, tmdbId));
                }

                foreach (var ep in matchedEps)
                {
                    var token = EncodeToken(new NzbPayloadToken(
                        "consumet",
                        config.ConsumetProvider,
                        show.Id,
                        show.Title,
                        ep.Id,
                        sNum,
                        ep.Number,
                        tmdbId,
                        tvdbId,
                        imdbId,
                        isMovie));

                    var releaseTitle = isMovie
                        ? $"[AnimeKai] {FormatMovieTitleWithYear(SanitizeTitle(show.Title), resolvedYear)} [1080p][WEB-DL][English][Dual-Audio][Multi-Sub]"
                        : $"[AnimeKai] {SanitizeTitle(show.Title)} - S{sNum:D2}E{ep.Number:D2} [1080p][WEB-DL][English][Dual-Audio][Multi-Sub]";

                    var downloadUrl = $"{requestBaseUrl.TrimEnd('/')}/AnimeKai/Newznab?t=get&id={Uri.EscapeDataString(token)}&apikey={Uri.EscapeDataString(apiKey)}";
                    items.Add(BuildRssItem(releaseTitle, downloadUrl, token, category, sNum, ep.Number, tvdbId, imdbId, tmdbId));
                }
            }

            foreach (var (r, info) in await mtTask.ConfigureAwait(false))
            {
                if (info?.Episodes == null || info.Episodes.Count == 0)
                {
                    continue;
                }

                var matchedEps = isMovie
                    ? info.Episodes.Take(1).ToList()
                    : info.Episodes.Where(e => (!season.HasValue || (e.Season ?? 1) == season.Value) && (!episode.HasValue || (e.Number ?? 1) == episode.Value)).Take(5).ToList();

                var cat = isMovie ? "2040" : "5040";
                foreach (var ep in matchedEps)
                {
                    var sNum = ep.Season ?? season ?? 1;
                    var epNum = ep.Number ?? episode ?? 1;
                    var token = EncodeToken(new NzbPayloadToken(
                        "moviestv",
                        r.Provider,
                        info.Id,
                        info.Title,
                        ep.Id,
                        sNum,
                        epNum,
                        tmdbId,
                        tvdbId,
                        imdbId,
                        isMovie));
                    var mtYear = ExtractYear(info.ReleaseDate ?? r.ReleaseDate) ?? resolvedYear;
                    var releaseTitle = isMovie
                        ? $"[MovieTv] {FormatMovieTitleWithYear(SanitizeTitle(info.Title), mtYear)} [1080p][WEB-DL][English][Multi-Sub]"
                        : $"[MovieTv] {SanitizeTitle(info.Title)} - S{sNum:D2}E{epNum:D2} [1080p][WEB-DL][English][Multi-Sub]";
                    var downloadUrl = $"{requestBaseUrl.TrimEnd('/')}/AnimeKai/Newznab?t=get&id={Uri.EscapeDataString(token)}&apikey={Uri.EscapeDataString(apiKey)}";
                    items.Add(BuildRssItem(releaseTitle, downloadUrl, token, cat, sNum, epNum, tvdbId, imdbId, tmdbId));
                }
            }

            if (_mediathekClient != null && config.Mediathek.EnableMediathek && config.Mediathek.EnableMediathekNewznab)
            {
                try
                {
                    var medQuery = new ApiQueryDto
                    {
                        Queries = new System.Collections.ObjectModel.Collection<QueryFieldsDto>
                        {
                            new() { Fields = new System.Collections.ObjectModel.Collection<QueryFieldType> { QueryFieldType.Topic, QueryFieldType.Title }, Query = resolvedQuery ?? string.Empty }
                        },
                        SortBy = SortBy.Timestamp,
                        SortOrder = SortOrder.Desc,
                        Future = false,
                        Size = 5,
                        Offset = 0
                    };
                    var medRes = await _mediathekClient.SearchAsync(medQuery, cancellationToken).ConfigureAwait(false);
                    var medCat = isMovie ? "2040" : "5040";
                    foreach (var m in medRes.Results)
                    {
                        var videoUrls = m.VideoUrls?
                            .Where(v => !string.IsNullOrWhiteSpace(v.Url))
                            .OrderByDescending(v => (int)v.Quality)
                            .ToList();
                        if (videoUrls == null || videoUrls.Count == 0)
                        {
                            continue;
                        }

                        var langTag = DetectMediathekLanguageTag(m.Title, m.Description, m.Channel);
                        var sNum = season ?? 1;
                        var epNum = episode ?? 1;
                        foreach (var v in videoUrls)
                        {
                            var qTag = v.Quality switch
                            {
                                >= 3 => "1080p",
                                2 => "720p",
                                _ => "480p"
                            };
                            var token = EncodeToken(new NzbPayloadToken(
                                "mediathek",
                                m.Channel,
                                m.Id,
                                string.IsNullOrWhiteSpace(m.Topic) ? m.Title : m.Topic,
                                v.Url,
                                sNum,
                                epNum,
                                tmdbId,
                                tvdbId,
                                imdbId,
                                isMovie));
                            var releaseTitle = $"[StreamHub-Mediathek] {SanitizeTitle(m.Topic)} - {SanitizeTitle(m.Title)} [{m.Channel}][{qTag}][WEB-DL][{langTag}]";
                            var downloadUrl = $"{requestBaseUrl.TrimEnd('/')}/StreamHub/Newznab?t=get&id={Uri.EscapeDataString(token)}&apikey={Uri.EscapeDataString(apiKey)}";
                            items.Add(BuildRssItem(releaseTitle, downloadUrl, token, medCat, sNum, epNum, tvdbId, imdbId, tmdbId));
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Mediathek Newznab search failed for '{Query}'", resolvedQuery);
                }
            }
            if (items.Count == 0 && !string.IsNullOrWhiteSpace(resolvedQuery) && (config.EnableConsumet || config.Streaming.EnableStreamingChannels))
            {
                int? parsedTmdb = int.TryParse(tmdbId, out var tid) ? tid : null;
                _requestService?.RememberUpcomingRequest(resolvedQuery, parsedTmdb, "Newznab/Arr");
            }
        }

        XNamespace newznab = "http://www.newznab.com/DTD/2010/feeds/attributes/";
        var rss = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement("rss",
                new XAttribute("version", "2.0"),
                new XAttribute(XNamespace.Xmlns + "newznab", newznab),
                new XElement("channel",
                    new XElement("title", "StreamHub Newznab"),
                    new XElement("description", "StreamHub Multi-Platform HLS & Mediathek Indexer"),
                    new XElement(newznab + "response",
                        new XAttribute("offset", "0"),
                        new XAttribute("total", items.Count.ToString(CultureInfo.InvariantCulture))),
                    items)));

        return rss.Declaration + Environment.NewLine + rss;
    }

    /// <summary>
    /// Generates a synthetic XML NZB file embedding the release token for AnimeDownloadEmulationService.
    /// </summary>
    public string BuildSyntheticNzb(string encodedToken)
    {
        var token = DecodeToken(encodedToken);
        var title = token?.ShowTitle ?? "AnimeKai Release";
        XNamespace nzbNs = "http://www.newzbin.com/DTD/2003/nzb";
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(nzbNs + "nzb",
                new XElement(nzbNs + "head",
                    new XElement(nzbNs + "meta", new XAttribute("type", "title"), title),
                    new XElement(nzbNs + "meta", new XAttribute("type", "animekai-token"), encodedToken)),
                new XElement(nzbNs + "file",
                    new XAttribute("poster", "AnimeKai"),
                    new XAttribute("date", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("subject", $"{title}.mkv"),
                    new XElement(nzbNs + "groups", new XElement(nzbNs + "group", "alt.binaries.animekai")),
                    new XElement(nzbNs + "segments",
                        new XElement(nzbNs + "segment", new XAttribute("bytes", "350000000"), new XAttribute("number", "1"), $"animekai-{Guid.NewGuid():N}@animekai.local")))));

        return doc.Declaration + Environment.NewLine + doc;
    }

    internal static string EncodeToken(NzbPayloadToken payload) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static NzbPayloadToken? DecodeToken(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return null;
        }

        try
        {
            var b64 = encoded.Replace('-', '+').Replace('_', '/');
            switch (b64.Length % 4)
            {
                case 2: b64 += "=="; break;
                case 3: b64 += "="; break;
            }

            var json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            return JsonSerializer.Deserialize<NzbPayloadToken>(json);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<string?> ResolveTitleFromExternalIdAsync(string? tvdbId, string? imdbId, string? tmdbId, CancellationToken cancellationToken)
    {
        var (source, id) = !string.IsNullOrWhiteSpace(tvdbId) ? ("thetvdb", tvdbId)
            : !string.IsNullOrWhiteSpace(tmdbId) ? ("themoviedb", tmdbId)
            : !string.IsNullOrWhiteSpace(imdbId) ? ("imdb", imdbId)
            : (null, null);

        if (source == null || string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var cacheKey = $"{source}:{id}";
        if (ExternalTitleCache.TryGetValue(cacheKey, out var cachedTitle))
        {
            return cachedTitle;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var url = $"https://api.ani.zip/mappings?{source}_id={Uri.EscapeDataString(id)}";
            var json = await _httpClient.GetStringAsync(url, timeoutCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("episodes", out var epsEl) && epsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var epProp in epsEl.EnumerateObject())
                {
                    if (epProp.Value.TryGetProperty("airdate", out var airEl) && airEl.ValueKind == JsonValueKind.String)
                    {
                        var yr = ExtractYear(airEl.GetString());
                        if (!string.IsNullOrEmpty(yr))
                        {
                            ExternalYearCache[cacheKey] = yr;
                            break;
                        }
                    }
                }
            }
            if (doc.RootElement.TryGetProperty("titles", out var titles))
            {
                foreach (var key in new[] { "en", "x-jat", "ja" })
                {
                    if (titles.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(val.GetString()))
                    {
                        var cleaned = CleanExternalTitle(val.GetString()!);
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            ExternalTitleCache[cacheKey] = cleaned;
                            return cleaned;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ani.zip title resolution failed for {Source}={Id}", source, id);
        }

        return null;
    }

    private static string CleanExternalTitle(string raw)
    {
        var s = raw.Replace('`', '\'').Trim();
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s*\(\d{4}\)\s*$", string.Empty).Trim();
    }

    private static string? GetCachedExternalYear(string? tvdbId, string? imdbId, string? tmdbId)
    {
        var (source, id) = !string.IsNullOrWhiteSpace(tvdbId) ? ("thetvdb", tvdbId)
            : !string.IsNullOrWhiteSpace(tmdbId) ? ("themoviedb", tmdbId)
            : !string.IsNullOrWhiteSpace(imdbId) ? ("imdb", imdbId)
            : (null, null);
        return source != null && !string.IsNullOrWhiteSpace(id) && ExternalYearCache.TryGetValue($"{source}:{id}", out var yr) ? yr : null;
    }

    private static string? ExtractYear(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(raw, @"\b(19|20)\d{2}\b");
        return m.Success ? m.Value : null;
    }

    private static string FormatMovieTitleWithYear(string title, string? year)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(title, @"\b(19|20)\d{2}\b") || string.IsNullOrWhiteSpace(year))
        {
            return title;
        }
        return $"{title} ({year})";
    }

    private async Task<List<ConsumetSearchItem>> SearchConsumetAsync(string query, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var provider = string.IsNullOrWhiteSpace(config.ConsumetProvider) ? "hianime" : config.ConsumetProvider.ToLowerInvariant();
        var cacheKey = $"{provider}:{query}";
        if (SearchCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
        {
            return cached.Items;
        }

        var list = new List<ConsumetSearchItem>();
        try
        {
            var baseUrl = config.ConsumetApiUrl.TrimEnd('/');
            var url = $"{baseUrl}/anime/{provider}/search/{Uri.EscapeDataString(query)}";
            var json = await _httpClient.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("results", out var resEl) && resEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in resEl.EnumerateArray())
                {
                    var id = r.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    var title = r.TryGetProperty("title", out var tEl) ? HttpUtility.HtmlDecode(tEl.GetString()) : null;
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(title))
                    {
                        list.Add(new ConsumetSearchItem(id, title));
                    }
                }
            }
            if (list.Count > 0)
            {
                SearchCache[cacheKey] = (DateTime.UtcNow.AddMinutes(5), list);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Consumet Newznab search failed for {Query}", query);
        }

        return list;
    }

    private static List<ConsumetSearchItem> RankAndFilterConsumetResults(List<ConsumetSearchItem> items, string query, int? season)
    {
        var qTokens = query.ToLowerInvariant().Split(new[] { ' ', ':', '-', '_', '!', '?' }, StringSplitOptions.RemoveEmptyEntries).Where(t => t.Length > 1).ToHashSet();
        if (qTokens.Count == 0) return items;
        var scored = items.Select(item =>
        {
            var tLower = item.Title.ToLowerInvariant();
            var tTokens = tLower.Split(new[] { ' ', ':', '-', '_', '!', '?' }, StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var overlap = qTokens.Count(t => tTokens.Contains(t));
            var bonus = (season is >= 2 && (tLower.Contains($"season {season}") || tLower.Contains($" {season}"))) ? 1 : 0;
            return (item, score: overlap * 10 + bonus - (tLower.Contains("special") || tLower.Contains("recap") ? 2 : 0));
        }).Where(x => x.score >= 10).OrderByDescending(x => x.score).Select(x => x.item).ToList();
        return scored.Count > 0 ? scored : items.Take(1).ToList();
    }

    private async Task<ConsumetAnimeInfo?> FetchConsumetInfoAsync(string slug, PluginConfiguration config, CancellationToken cancellationToken)
    {
        try
        {
            var baseUrl = config.ConsumetApiUrl.TrimEnd('/');
            var provider = string.IsNullOrWhiteSpace(config.ConsumetProvider) ? "hianime" : config.ConsumetProvider.ToLowerInvariant();
            var url = $"{baseUrl}/anime/{provider}/info/{Uri.EscapeDataString(slug)}";
            var json = await _httpClient.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<ConsumetAnimeInfo>(json);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Consumet Newznab info failed for {Slug}", slug);
            return null;
        }
    }

    private static string DetectMediathekLanguageTag(string? title, string? description, string? channel)
    {
        var combined = $"{title} {description} {channel}";
        if (combined.Contains("OmU", StringComparison.OrdinalIgnoreCase) || combined.Contains("OV", StringComparison.OrdinalIgnoreCase))
        {
            return "English.GermanSub";
        }

        if (combined.Contains("französisch", StringComparison.OrdinalIgnoreCase) || combined.Contains("ARTE.FR", StringComparison.OrdinalIgnoreCase))
        {
            return "French";
        }

        if (combined.Contains("englisch", StringComparison.OrdinalIgnoreCase))
        {
            return "English";
        }

        return "German";
    }

    private static XElement BuildRssItem(
        string title,
        string downloadUrl,
        string guid,
        string category,
        int season,
        int episode,
        string? tvdbId,
        string? imdbId,
        string? tmdbId)
    {
        XNamespace newznab = "http://www.newznab.com/DTD/2010/feeds/attributes/";
        var pubDate = DateTimeOffset.UtcNow.ToString("r", CultureInfo.InvariantCulture);
        var item = new XElement("item",
            new XElement("title", title),
            new XElement("guid", new XAttribute("isPermaLink", "false"), guid),
            new XElement("link", downloadUrl),
            new XElement("pubDate", pubDate),
            new XElement("category", category),
            new XElement("enclosure",
                new XAttribute("url", downloadUrl),
                new XAttribute("length", "350000000"),
                new XAttribute("type", "application/x-nzb")),
            new XElement(newznab + "attr", new XAttribute("name", "category"), new XAttribute("value", category)),
            new XElement(newznab + "attr", new XAttribute("name", "size"), new XAttribute("value", "350000000")),
            new XElement(newznab + "attr", new XAttribute("name", "season"), new XAttribute("value", season.ToString(CultureInfo.InvariantCulture))),
            new XElement(newznab + "attr", new XAttribute("name", "episode"), new XAttribute("value", episode.ToString(CultureInfo.InvariantCulture))));

        if (!string.IsNullOrWhiteSpace(tvdbId))
        {
            item.Add(new XElement(newznab + "attr", new XAttribute("name", "tvdbid"), new XAttribute("value", tvdbId)));
        }

        if (!string.IsNullOrWhiteSpace(imdbId))
        {
            item.Add(new XElement(newznab + "attr", new XAttribute("name", "imdb"), new XAttribute("value", imdbId.TrimStart('t'))));
        }

        if (!string.IsNullOrWhiteSpace(tmdbId))
        {
            item.Add(new XElement(newznab + "attr", new XAttribute("name", "tmdbid"), new XAttribute("value", tmdbId)));
        }

        return item;
    }

    private static string SanitizeTitle(string title) =>
        title.Replace('/', ' ').Replace('\\', ' ').Trim();

    private sealed record ConsumetSearchItem(string Id, string Title);
}

internal sealed record NzbPayloadToken(
    string Source,
    string Provider,
    string ShowSlug,
    string ShowTitle,
    string EpisodeId,
    int Season,
    int Episode,
    string? TmdbId,
    string? TvdbId,
    string? ImdbId,
    bool IsMovie);
