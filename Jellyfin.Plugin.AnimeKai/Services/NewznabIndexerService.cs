using System;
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
using Jellyfin.Plugin.AnimeKai.Configuration;
using Jellyfin.Plugin.AnimeKai.Providers.Consumet;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services;

/// <summary>
/// Newznab-compatible search indexer and synthetic NZB generator for Prowlarr, Sonarr, and Radarr.
/// </summary>
public class NewznabIndexerService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<NewznabIndexerService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="NewznabIndexerService"/> class.
    /// </summary>
    public NewznabIndexerService(HttpClient httpClient, ILogger<NewznabIndexerService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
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
                    new XAttribute("title", "AnimeKai"),
                    new XAttribute("strapline", "AnimeKai Fan-Edits & Consumet HLS Indexer")),
                new XElement("limits", new XAttribute("max", "100"), new XAttribute("default", "50")),
                new XElement("searching",
                    new XElement("search", new XAttribute("available", "yes"), new XAttribute("supportedParams", "q")),
                    new XElement("tv-search", new XAttribute("available", "yes"), new XAttribute("supportedParams", "q,tvdbid,imdbid,tmdbid,season,ep")),
                    new XElement("movie-search", new XAttribute("available", "yes"), new XAttribute("supportedParams", "q,imdbid,tmdbid"))),
                new XElement("categories",
                    new XElement("category", new XAttribute("id", "2000"), new XAttribute("name", "Movies"),
                        new XElement("subcat", new XAttribute("id", "2040"), new XAttribute("name", "Movies/HD"))),
                    new XElement("category", new XAttribute("id", "5000"), new XAttribute("name", "TV"),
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
                    ? "[AnimeKai] AnimeKai Newznab Movie Feed Ready (2026) [1080p][Multi-Audio][Multi-Sub]"
                    : "[AnimeKai] AnimeKai Newznab Anime Feed Ready - S01E01 [1080p][Multi-Audio][Multi-Sub]";
                var downloadUrl = $"{requestBaseUrl.TrimEnd('/')}/AnimeKai/Newznab?t=get&id={Uri.EscapeDataString(token)}&apikey={Uri.EscapeDataString(apiKey)}";
                items.Add(BuildRssItem(releaseTitle, downloadUrl, token, cat, 1, 1, tvdbId, imdbId, tmdbId));
            }
        }
        else if (!string.IsNullOrWhiteSpace(config.ConsumetApiUrl))
        {
            var results = await SearchConsumetAsync(resolvedQuery, config, cancellationToken).ConfigureAwait(false);
            foreach (var show in results.Take(5))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = await FetchConsumetInfoAsync(show.Id, config, cancellationToken).ConfigureAwait(false);
                if (info?.Episodes == null || info.Episodes.Count == 0)
                {
                    continue;
                }

                var matchedEps = episode.HasValue
                    ? info.Episodes.Where(e => e.Number == episode.Value).ToList()
                    : info.Episodes.Take(isMovie ? 1 : 5).ToList();

                var category = isMovie ? "2040" : "5070";
                var sNum = season ?? 1;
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
                        ? $"[AnimeKai] {SanitizeTitle(show.Title)} (1080p WEB-DL Multi-Sub)"
                        : $"[AnimeKai] {SanitizeTitle(show.Title)} - S{sNum:D2}E{ep.Number:D2} [1080p][Multi-Audio][Multi-Sub]";

                    var downloadUrl = $"{requestBaseUrl.TrimEnd('/')}/AnimeKai/Newznab?t=get&id={Uri.EscapeDataString(token)}&apikey={Uri.EscapeDataString(apiKey)}";
                    items.Add(BuildRssItem(releaseTitle, downloadUrl, token, category, sNum, ep.Number, tvdbId, imdbId, tmdbId));
                }
            }
        }

        XNamespace newznab = "http://www.newznab.com/DTD/2010/feeds/attributes/";
        var rss = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement("rss",
                new XAttribute("version", "2.0"),
                new XAttribute(XNamespace.Xmlns + "newznab", newznab),
                new XElement("channel",
                    new XElement("title", "AnimeKai Newznab"),
                    new XElement("description", "AnimeKai Fan-Edits & Consumet HLS Gateway"),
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

        try
        {
            var url = $"https://api.ani.zip/mappings?{source}_id={Uri.EscapeDataString(id)}";
            var json = await _httpClient.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("titles", out var titles))
            {
                foreach (var key in new[] { "en", "x-jat", "ja" })
                {
                    if (titles.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(val.GetString()))
                    {
                        return val.GetString();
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

    private async Task<List<ConsumetSearchItem>> SearchConsumetAsync(string query, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var list = new List<ConsumetSearchItem>();
        try
        {
            var baseUrl = config.ConsumetApiUrl.TrimEnd('/');
            var provider = string.IsNullOrWhiteSpace(config.ConsumetProvider) ? "hianime" : config.ConsumetProvider.ToLowerInvariant();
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
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Consumet Newznab search failed for {Query}", query);
        }

        return list;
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
