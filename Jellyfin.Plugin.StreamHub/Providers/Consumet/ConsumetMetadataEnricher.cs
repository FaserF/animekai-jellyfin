using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Consumet;

/// <summary>
/// Enriches Consumet anime series and episodes with AniList + ani.zip metadata
/// (titles, plots, IMDb/TMDB/TVDB IDs, ratings, air dates, posters, and banners).
/// </summary>
internal static class ConsumetMetadataEnricher
{
    private const string AniListQuery = """
        query ($search: String) {
          Page(page: 1, perPage: 10) {
            media(search: $search, type: ANIME) {
              id
              idMal
              format
              duration
              startDate { year }
              title { english romaji native }
              description(asHtml: false)
              averageScore
              genres
              coverImage { extraLarge large }
              bannerImage
              studios(isMain: true) { nodes { name } }
              relations {
                edges {
                  relationType
                  node {
                    format
                    title { english romaji }
                  }
                }
              }
            }
          }
        }
        """;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime FetchedUtc, ConsumetWatchResponse Watch)> WatchCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime FetchedUtc, EnrichedSeriesMeta Meta)> SeriesCache = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<ConsumetWatchResponse?> FetchWatchMetadataAsync(
        HttpClient httpClient,
        string strmUrl,
        string? consumetApiUrl,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string watchUrl;
        var m3u8Match = System.Text.RegularExpressions.Regex.Match(
            strmUrl,
            @"^(https?://[^/]+)/anime/([^/]+)/stream/([^/]+)/master\.m3u8",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m3u8Match.Success)
        {
            watchUrl = $"{m3u8Match.Groups[1].Value}/anime/{m3u8Match.Groups[2].Value}/watch/{Uri.EscapeDataString(m3u8Match.Groups[3].Value)}";
        }
        else
        {
            var mkvMatch = System.Text.RegularExpressions.Regex.Match(
                strmUrl,
                @"/AnimeKai/Stream/consumet/([^/]+)/([^/]+)\.mkv",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!mkvMatch.Success)
            {
                return null;
            }

            var baseUrl = string.IsNullOrWhiteSpace(consumetApiUrl) ? "http://consumet-proxy:3000/" : (consumetApiUrl.EndsWith('/') ? consumetApiUrl : consumetApiUrl + "/");
            watchUrl = $"{baseUrl}anime/{mkvMatch.Groups[1].Value}/watch/{Uri.EscapeDataString(mkvMatch.Groups[2].Value)}";
        }

        if (WatchCache.TryGetValue(watchUrl, out var cached) && (DateTime.UtcNow - cached.FetchedUtc).TotalMinutes < 30)
        {
            return cached.Watch;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            var res = await httpClient.GetAsync(watchUrl, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var watch = JsonSerializer.Deserialize<ConsumetWatchResponse>(json);
            if (watch != null)
            {
                WatchCache[watchUrl] = (DateTime.UtcNow, watch);
            }

            return watch;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not fetch Consumet watch metadata from {Url}", watchUrl);
            return null;
        }
    }

    internal static Task<EnrichedSeriesMeta?> FetchAsync(
        HttpClient httpClient,
        string searchTitle,
        ILogger logger,
        CancellationToken cancellationToken)
        => FetchAsync(httpClient, searchTitle, logger, cancellationToken, expectMovie: false, targetSeason: 1, nfoHints: null);

    internal static async Task<EnrichedSeriesMeta?> FetchAsync(
        HttpClient httpClient,
        string searchTitle,
        ILogger logger,
        CancellationToken cancellationToken,
        bool expectMovie,
        int targetSeason = 1,
        ExistingNfoHints? nfoHints = null)
    {
        if (string.IsNullOrWhiteSpace(searchTitle))
        {
            return null;
        }

        var (cleanTitle, preferredYear) = ConsumetEpisodeFallbackEnricher.SplitYearFromTitle(searchTitle);
        if (targetSeason <= 1)
        {
            preferredYear ??= nfoHints?.Year;
        }
        var cacheKey = $"{cleanTitle}|m={expectMovie}|s={targetSeason}|y={preferredYear}";
        if (SeriesCache.TryGetValue(cacheKey, out var cachedSeries) && (DateTime.UtcNow - cachedSeries.FetchedUtc).TotalHours < 12)
        {
            return cachedSeries.Meta;
        }

        try
        {
            var selectedMedia = await QueryBestAniListMediaAsync(httpClient, cleanTitle, preferredYear, expectMovie, cancellationToken).ConfigureAwait(false);
            if (!selectedMedia.HasValue)
            {
                var alt = expectMovie
                    ? ConsumetEpisodeFallbackEnricher.StripMovieNumberNoise(cleanTitle)
                    : ConsumetEpisodeFallbackEnricher.StripArcNoise(cleanTitle);
                if (!string.Equals(alt, cleanTitle, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(alt))
                {
                    selectedMedia = await QueryBestAniListMediaAsync(httpClient, alt, preferredYear, expectMovie, cancellationToken).ConfigureAwait(false);
                }

                // Movie fallback: retry subtitle after "movie"/":"/"-" or trailing two words (e.g. Donghua Pinyin titles like "Sword Dao Chen Xin" -> "Chen Xin")
                if (!selectedMedia.HasValue && expectMovie)
                {
                    var subtitle = Regex.Replace(cleanTitle, @"^.*?(?:\bmovie\b\s*[:-]*\s*|:\s+|\s+-\s+)", string.Empty, RegexOptions.IgnoreCase).Trim();
                    var candidates = new List<string>();
                    if (!string.IsNullOrWhiteSpace(subtitle) && !string.Equals(subtitle, cleanTitle, StringComparison.OrdinalIgnoreCase))
                    {
                        candidates.Add(subtitle);
                    }

                    var words = cleanTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length >= 3)
                    {
                        candidates.Add($"{words[^2]} {words[^1]}");
                    }

                    foreach (var cand in candidates)
                    {
                        var probed = await QueryBestAniListMediaAsync(httpClient, cand, preferredYear, expectMovie: true, cancellationToken).ConfigureAwait(false);
                        if (probed.HasValue)
                        {
                            var candTokens = cand.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            var tObj = probed.Value.TryGetProperty("title", out var ptEl) ? ptEl : default;
                            var allTitles = $"{GetStr(tObj, "english")} {GetStr(tObj, "romaji")}".ToLowerInvariant();
                            if (candTokens.All(tok => tok.Length >= 2 && allTitles.Contains(tok, StringComparison.Ordinal)))
                            {
                                selectedMedia = probed;
                                break;
                            }
                        }
                    }
                }
            }

            if (!selectedMedia.HasValue)
            {
                if (!selectedMedia.HasValue && expectMovie)
                {
                    var jikanMovie = await TryFetchJikanMovieMetaAsync(httpClient, cleanTitle, logger, cancellationToken).ConfigureAwait(false);
                    if (jikanMovie != null)
                    {
                        SeriesCache[cacheKey] = (DateTime.UtcNow, jikanMovie);
                        return jikanMovie;
                    }
                }

                if (!expectMovie)
                {
                    var fallbackEps = new Dictionary<int, EnrichedEpisodeMeta>();
                    await ConsumetEpisodeFallbackEnricher.EnrichMissingEpisodesAsync(
                        httpClient, fallbackEps, targetSeason, cleanTitle, nfoHints, nfoHints?.TvdbId, nfoHints?.ImdbId, null, logger, cancellationToken).ConfigureAwait(false);
                    if (fallbackEps.Count > 0)
                    {
                        var fbResult = new EnrichedSeriesMeta(
                            nfoHints?.Title ?? cleanTitle,
                            null,
                            string.Empty,
                            null,
                            null,
                            Array.Empty<string>(),
                            null,
                            null,
                            nfoHints?.ImdbId,
                            nfoHints?.TmdbId,
                            nfoHints?.TvdbId,
                            fallbackEps,
                            false);
                        SeriesCache[cacheKey] = (DateTime.UtcNow, fbResult);
                        return fbResult;
                    }
                }

                return null;
            }

            var mediaEl = selectedMedia.Value;

            var alId = mediaEl.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var idVal) ? idVal : 0;
            int? malId = mediaEl.TryGetProperty("idMal", out var malEl) && malEl.TryGetInt32(out var malVal) && malVal > 0 ? malVal : null;
            int? runtimeMinutes = mediaEl.TryGetProperty("duration", out var durEl) && durEl.TryGetInt32(out var durVal) && durVal > 0 ? durVal : null;
            int? releaseYear = mediaEl.TryGetProperty("startDate", out var sdEl) && sdEl.ValueKind == JsonValueKind.Object &&
                               sdEl.TryGetProperty("year", out var yrEl) && yrEl.TryGetInt32(out var yrVal) && yrVal > 1900 ? yrVal : null;
            var alFormat = GetStr(mediaEl, "format");
            var isMovie = string.Equals(alFormat, "MOVIE", StringComparison.OrdinalIgnoreCase);

            string? parentTitle = null;
            if (mediaEl.TryGetProperty("relations", out var relEl) &&
                relEl.TryGetProperty("edges", out var edgesEl) &&
                edgesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var edge in edgesEl.EnumerateArray())
                {
                    var relType = GetStr(edge, "relationType");
                    if (!string.Equals(relType, "PARENT", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(relType, "PREQUEL", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var nodeFmt = edge.TryGetProperty("node", out var nodeEl) ? GetStr(nodeEl, "format") : null;
                    if ((string.Equals(nodeFmt, "TV", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(nodeFmt, "ONA", StringComparison.OrdinalIgnoreCase)) &&
                        nodeEl.TryGetProperty("title", out var ntEl))
                    {
                        parentTitle = GetStr(ntEl, "english") ?? GetStr(ntEl, "romaji");
                        if (!string.IsNullOrWhiteSpace(parentTitle))
                        {
                            break;
                        }
                    }
                }
            }
            var titleEl = mediaEl.TryGetProperty("title", out var tEl) ? tEl : default;
            var enTitle = GetStr(titleEl, "english");
            var romajiTitle = GetStr(titleEl, "romaji");
            var title = !string.IsNullOrWhiteSpace(enTitle) ? enTitle : (!string.IsNullOrWhiteSpace(romajiTitle) ? romajiTitle : searchTitle);

            var plot = CleanDescription(GetStr(mediaEl, "description"));
            double? rating = mediaEl.TryGetProperty("averageScore", out var scEl) && scEl.TryGetDouble(out var scVal) && scVal > 0
                ? Math.Round(scVal / 10.0, 1)
                : null;

            var genres = new List<string>();
            if (mediaEl.TryGetProperty("genres", out var gEl) && gEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in gEl.EnumerateArray())
                {
                    var gv = g.GetString();
                    if (!string.IsNullOrWhiteSpace(gv))
                    {
                        genres.Add(gv);
                    }
                }
            }

            string? studio = null;
            if (mediaEl.TryGetProperty("studios", out var stEl) &&
                stEl.TryGetProperty("nodes", out var nodesEl) &&
                nodesEl.ValueKind == JsonValueKind.Array)
            {
                studio = nodesEl.EnumerateArray().Select(n => GetStr(n, "name")).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            }

            string? posterUrl = null;
            if (mediaEl.TryGetProperty("coverImage", out var covEl))
            {
                posterUrl = GetStr(covEl, "extraLarge") ?? GetStr(covEl, "large");
            }

            var bannerUrl = GetStr(mediaEl, "bannerImage");

            string? imdbId = null;
            string? tmdbId = null;
            string? tvdbId = null;
            int? aniZipSeason = null;
            var episodes = new Dictionary<int, EnrichedEpisodeMeta>();

            if (alId > 0)
            {
                (imdbId, tmdbId, tvdbId, var zipPoster, var zipBanner, aniZipSeason) = await FetchAniZipAsync(httpClient, alId, episodes, logger, cancellationToken).ConfigureAwait(false);
                posterUrl ??= zipPoster;
                bannerUrl ??= zipBanner;
            }

            imdbId ??= nfoHints?.ImdbId;
            tmdbId ??= nfoHints?.TmdbId;
            tvdbId ??= nfoHints?.TvdbId;

            // ani.zip's crowdsourced themoviedb_id can occasionally map to an unrelated show (e.g. 248947 -> Jazz for Two);
            // for TV series, prefer TVDB + IMDb when both are available unless tmdbId came from an existing NFO.
            if (!isMovie && !expectMovie && !string.IsNullOrWhiteSpace(tvdbId) && !string.IsNullOrWhiteSpace(imdbId) &&
                string.IsNullOrWhiteSpace(nfoHints?.TmdbId))
            {
                tmdbId = null;
            }

            if (string.IsNullOrWhiteSpace(plot) && malId is > 0)
            {
                var jikanPlot = await ConsumetEpisodeFallbackEnricher.TryFetchJikanSynopsisAsync(httpClient, malId.Value, logger, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(jikanPlot))
                {
                    plot = CleanDescription(jikanPlot);
                }
            }

            if (!isMovie && !expectMovie)
            {
                if (targetSeason > 1 && aniZipSeason == 1)
                {
                    episodes.Clear();
                }

                await ConsumetEpisodeFallbackEnricher.EnrichMissingEpisodesAsync(
                    httpClient,
                    episodes,
                    targetSeason > 1 ? targetSeason : (aniZipSeason ?? 1),
                    title ?? cleanTitle,
                    nfoHints,
                    tvdbId,
                    imdbId,
                    malId,
                    logger,
                    cancellationToken).ConfigureAwait(false);
            }

            var result = new EnrichedSeriesMeta(
                title!,
                romajiTitle,
                plot,
                studio,
                rating,
                genres,
                posterUrl,
                bannerUrl,
                imdbId,
                tmdbId,
                tvdbId,
                episodes,
                isMovie,
                alFormat,
                parentTitle,
                aniZipSeason,
                malId,
                releaseYear,
                runtimeMinutes);
            SeriesCache[cacheKey] = (DateTime.UtcNow, result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "AniList/ani.zip enrichment failed for {Title}", searchTitle);
            return null;
        }
    }

    internal static async Task DownloadArtworkIfMissingAsync(
        HttpClient httpClient,
        string showDir,
        string? posterUrl,
        string? bannerUrl,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        await TryDownloadAsync(httpClient, posterUrl, Path.Combine(showDir, "poster.jpg"), logger, cancellationToken).ConfigureAwait(false);
        await TryDownloadAsync(httpClient, bannerUrl, Path.Combine(showDir, "backdrop.jpg"), logger, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(string? ImdbId, string? TmdbId, string? TvdbId, string? Poster, string? Banner, int? SeasonNumber)> FetchAniZipAsync(
        HttpClient httpClient,
        int aniListId,
        Dictionary<int, EnrichedEpisodeMeta> episodes,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.ani.zip/mappings?anilist_id={aniListId}");
            req.Headers.TryAddWithoutValidation("User-Agent", "AnimeKai-Jellyfin/1.0");
            using var resp = await httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, null, null, null, null, null);
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = doc.RootElement;

            string? imdbId = null;
            string? tmdbId = null;
            string? tvdbId = null;
            if (root.TryGetProperty("mappings", out var mapEl) && mapEl.ValueKind == JsonValueKind.Object)
            {
                imdbId = GetStr(mapEl, "imdb_id");
                tmdbId = GetIntOrStr(mapEl, "themoviedb_id");
                tvdbId = GetIntOrStr(mapEl, "thetvdb_id");
            }

            string? poster = null;
            string? banner = null;
            if (root.TryGetProperty("images", out var imgEl) && imgEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var img in imgEl.EnumerateArray())
                {
                    var coverType = GetStr(img, "coverType");
                    var url = GetStr(img, "url");
                    if (string.Equals(coverType, "Poster", StringComparison.OrdinalIgnoreCase))
                    {
                        poster ??= url;
                    }
                    else if (string.Equals(coverType, "Fanart", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(coverType, "Banner", StringComparison.OrdinalIgnoreCase))
                    {
                        banner ??= url;
                    }
                }
            }

            int? seasonNumber = null;
            if (root.TryGetProperty("episodes", out var epsEl) && epsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in epsEl.EnumerateObject())
                {
                    if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epNum) || epNum <= 0)
                    {
                        continue;
                    }

                    var epObj = prop.Value;
                    if (!seasonNumber.HasValue && epObj.TryGetProperty("seasonNumber", out var snEl) && snEl.TryGetInt32(out var snVal) && snVal > 0)
                    {
                        seasonNumber = snVal;
                    }
                    string? epTitle = null;
                    if (epObj.TryGetProperty("title", out var epTitleEl) && epTitleEl.ValueKind == JsonValueKind.Object)
                    {
                        epTitle = GetStr(epTitleEl, "en") ?? GetStr(epTitleEl, "x-jat") ?? GetStr(epTitleEl, "de") ?? GetStr(epTitleEl, "ja");
                    }

                    var overview = GetStr(epObj, "overview") ?? GetStr(epObj, "summary");
                    var airDate = GetStr(epObj, "airDate") ?? GetStr(epObj, "airdate");
                    var image = GetStr(epObj, "image");
                    double? epRating = double.TryParse(GetStr(epObj, "rating"), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : null;

                    episodes[epNum] = new EnrichedEpisodeMeta(epTitle, overview, airDate, image, epRating);
                }
            }

            return (imdbId, tmdbId, tvdbId, poster, banner, seasonNumber);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "ani.zip lookup failed for AniList {Id}", aniListId);
            return (null, null, null, null, null, null);
        }
    }

    private static async Task TryDownloadAsync(HttpClient httpClient, string? url, string destPath, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url) || (File.Exists(destPath) && new FileInfo(destPath).Length > 512))
        {
            return;
        }

        try
        {
            var bytes = await httpClient.GetByteArrayAsync(url, cancellationToken).ConfigureAwait(false);
            if (bytes.Length > 512)
            {
                await File.WriteAllBytesAsync(destPath, bytes, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not download artwork {Url} to {Dest}", url, destPath);
        }
    }

    internal static string BuildConsumetStrmUrl(string episodeId, string baseUrl, string provider, string? publicServerUrl)
    {
        var publicBase = !string.IsNullOrWhiteSpace(publicServerUrl) ? publicServerUrl.TrimEnd('/') : string.Empty;
        return !string.IsNullOrWhiteSpace(publicBase)
            ? $"{publicBase}/AnimeKai/Stream/consumet/{Uri.EscapeDataString(provider)}/{Uri.EscapeDataString(episodeId)}.mkv"
            : $"{baseUrl.TrimEnd('/')}/anime/{Uri.EscapeDataString(provider)}/stream/{Uri.EscapeDataString(episodeId)}/master.m3u8";
    }

    internal static async Task WriteMultiVersionStrmAsync(string dir, string baseName, string baseStreamUrl, bool hasDub, CancellationToken ct)
    {
        var single = Path.Combine(dir, $"{baseName}.strm");
        var cleanBase = Regex.Replace(baseStreamUrl, @"[?&]category=(?:sub|dub)$", string.Empty, RegexOptions.IgnoreCase);
        var splitMulti = hasDub && (Plugin.Instance?.Configuration?.EnableMultiVersionFiles == true);
        if (!splitMulti)
        {
            await Jellyfin.Plugin.StreamHub.Services.AnimeStorageLinker.WriteIfChangedAsync(single, cleanBase, ct).ConfigureAwait(false);
            var oldDub = Path.Combine(dir, $"{baseName} - [English (Dub)].strm");
            var oldSub = Path.Combine(dir, $"{baseName} - [Japanese (Sub)].strm");
            if (File.Exists(oldDub)) File.Delete(oldDub);
            if (File.Exists(oldSub)) File.Delete(oldSub);
            return;
        }

        var sep = cleanBase.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var dubFile = Path.Combine(dir, $"{baseName} - [English (Dub)].strm");
        var subFile = Path.Combine(dir, $"{baseName} - [Japanese (Sub)].strm");
        await Jellyfin.Plugin.StreamHub.Services.AnimeStorageLinker.WriteIfChangedAsync(dubFile, $"{cleanBase}{sep}category=dub", ct).ConfigureAwait(false);
        await Jellyfin.Plugin.StreamHub.Services.AnimeStorageLinker.WriteIfChangedAsync(subFile, $"{cleanBase}{sep}category=sub", ct).ConfigureAwait(false);
        if (File.Exists(single))
        {
            File.Delete(single);
        }
    }

    internal static string MapSubtitleLanguage(string label)
    {
        var l = label.ToLowerInvariant();
        if (l.Contains("german") || l.Contains("deutsch")) return "deu";
        if (l.Contains("spanish") || l.Contains("español") || l.Contains("espanol")) return "spa";
        if (l.Contains("french") || l.Contains("français") || l.Contains("francais")) return "fra";
        if (l.Contains("arabic") || l.Contains("العربية")) return "ara";
        if (l.Contains("italian") || l.Contains("italiano")) return "ita";
        if (l.Contains("portuguese") || l.Contains("português") || l.Contains("portugues")) return "por";
        if (l.Contains("russian") || l.Contains("русский")) return "rus";
        if (l.Contains("japanese") || l.Contains("nihongo")) return "jpn";
        if (l.Contains("korean")) return "kor";
        if (l.Contains("chinese")) return "zho";
        if (l.Contains("turkish")) return "tur";
        if (l.Contains("polish")) return "pol";
        if (l.Contains("dutch")) return "nld";
        if (l.Contains("indonesian")) return "ind";
        if (l.Contains("vietnamese")) return "vie";
        if (l.Contains("thai")) return "tha";
        if (l.Contains("english")) return "eng";
        return "und";
    }

    private static string CleanDescription(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return Regex.Replace(raw, "<[^>]+>", string.Empty)
            .Replace("(Source: AniList)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    private static async Task<JsonElement?> QueryBestAniListMediaAsync(
        HttpClient httpClient,
        string search,
        int? preferredYear,
        bool expectMovie,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { query = AniListQuery, variables = new { search } }),
                Encoding.UTF8,
                "application/json")
        };
        req.Headers.TryAddWithoutValidation("User-Agent", "AnimeKai-Jellyfin/1.0");

        using var alResp = await httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!alResp.IsSuccessStatusCode)
        {
            return null;
        }

        using var alDoc = JsonDocument.Parse(await alResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        if (!alDoc.RootElement.TryGetProperty("data", out var dataEl) ||
            !dataEl.TryGetProperty("Page", out var pageEl) ||
            !pageEl.TryGetProperty("media", out var mediaArray) ||
            mediaArray.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return ConsumetEpisodeFallbackEnricher.SelectBestAniListCandidate(mediaArray, search, preferredYear, expectMovie);
    }

    private static async Task<EnrichedSeriesMeta?> TryFetchJikanMovieMetaAsync(
        HttpClient httpClient,
        string searchTitle,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await httpClient.GetAsync($"https://api.jikan.moe/v4/anime?q={Uri.EscapeDataString(searchTitle)}&type=movie&limit=5", cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var item in dataEl.EnumerateArray())
            {
                var title = GetStr(item, "title_english") ?? GetStr(item, "title") ?? searchTitle;
                var plot = CleanDescription(GetStr(item, "synopsis"));
                string? posterUrl = null;
                if (item.TryGetProperty("images", out var imgs) &&
                    imgs.TryGetProperty("jpg", out var jpg))
                {
                    posterUrl = GetStr(jpg, "large_image_url") ?? GetStr(jpg, "image_url");
                }

                int? year = item.TryGetProperty("year", out var yEl) && yEl.TryGetInt32(out var yv) && yv > 1900 ? yv : null;
                double? score = item.TryGetProperty("score", out var sEl) && sEl.TryGetDouble(out var sc) && sc > 0 ? Math.Round(sc, 1) : null;
                if (!string.IsNullOrWhiteSpace(posterUrl) || !string.IsNullOrWhiteSpace(plot))
                {
                    return new EnrichedSeriesMeta(
                        title,
                        GetStr(item, "title_japanese"),
                        plot,
                        null,
                        score,
                        Array.Empty<string>(),
                        posterUrl,
                        null,
                        null,
                        null,
                        null,
                        new Dictionary<int, EnrichedEpisodeMeta>(),
                        IsMovie: true,
                        Format: "MOVIE",
                        Year: year);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Jikan movie fallback failed for {Title}", searchTitle);
        }

        return null;
    }

    private static string? GetStr(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    private static string? GetIntOrStr(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val))
        {
            return null;
        }

        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString(),
            JsonValueKind.Number => val.GetRawText(),
            _ => null
        };
    }
}
