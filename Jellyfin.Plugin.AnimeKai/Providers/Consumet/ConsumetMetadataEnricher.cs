using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Providers.Consumet;

internal sealed record EnrichedEpisodeMeta(
    string? Title,
    string? Overview,
    string? AirDate,
    string? ImageUrl,
    double? Rating);

internal sealed record EnrichedSeriesMeta(
    string Title,
    string? OriginalTitle,
    string Plot,
    string? Studio,
    double? Rating,
    IReadOnlyList<string> Genres,
    string? PosterUrl,
    string? BannerUrl,
    string? ImdbId,
    string? TmdbId,
    string? TvdbId,
    IReadOnlyDictionary<int, EnrichedEpisodeMeta> Episodes);

/// <summary>
/// Enriches Consumet anime series and episodes with AniList + ani.zip metadata
/// (titles, plots, IMDb/TMDB/TVDB IDs, ratings, air dates, posters, and banners).
/// </summary>
internal static class ConsumetMetadataEnricher
{
    private const string AniListQuery = """
        query ($search: String) {
          Media(search: $search, type: ANIME) {
            id
            title { english romaji native }
            description(asHtml: false)
            averageScore
            genres
            coverImage { extraLarge large }
            bannerImage
            studios(isMain: true) { nodes { name } }
          }
        }
        """;

    internal static async Task<EnrichedSeriesMeta?> FetchAsync(
        HttpClient httpClient,
        string searchTitle,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(searchTitle))
        {
            return null;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { query = AniListQuery, variables = new { search = searchTitle } }),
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
                !dataEl.TryGetProperty("Media", out var mediaEl) ||
                mediaEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var alId = mediaEl.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var idVal) ? idVal : 0;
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
            var episodes = new Dictionary<int, EnrichedEpisodeMeta>();

            if (alId > 0)
            {
                (imdbId, tmdbId, tvdbId, var zipPoster, var zipBanner) = await FetchAniZipAsync(httpClient, alId, episodes, logger, cancellationToken).ConfigureAwait(false);
                posterUrl ??= zipPoster;
                bannerUrl ??= zipBanner;
            }

            return new EnrichedSeriesMeta(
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
                episodes);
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

    private static async Task<(string? ImdbId, string? TmdbId, string? TvdbId, string? Poster, string? Banner)> FetchAniZipAsync(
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
                return (null, null, null, null, null);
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

            if (root.TryGetProperty("episodes", out var epsEl) && epsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in epsEl.EnumerateObject())
                {
                    if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epNum) || epNum <= 0)
                    {
                        continue;
                    }

                    var epObj = prop.Value;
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

            return (imdbId, tmdbId, tvdbId, poster, banner);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "ani.zip lookup failed for AniList {Id}", aniListId);
            return (null, null, null, null, null);
        }
    }

    private static async Task TryDownloadAsync(HttpClient httpClient, string? url, string destPath, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url) || File.Exists(destPath))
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

    internal static string MapSubtitleLanguage(string label)
    {
        if (label.Contains("German", StringComparison.OrdinalIgnoreCase) || label.Contains("Deutsch", StringComparison.OrdinalIgnoreCase))
        {
            return "deu";
        }

        if (label.Contains("Spanish", StringComparison.OrdinalIgnoreCase))
        {
            return "spa";
        }

        if (label.Contains("French", StringComparison.OrdinalIgnoreCase))
        {
            return "fra";
        }

        return "eng";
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
