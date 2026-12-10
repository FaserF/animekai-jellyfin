using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Consumet;

internal sealed record ExistingNfoHints(
    string? Title,
    int? Year,
    string? TvdbId,
    string? TmdbId,
    string? ImdbId,
    string? TvMazeId);

/// <summary>
/// Multi-source metadata fallback helper (TVMaze + Jikan/MAL + NFO ID hints + AniList candidate scoring)
/// so anime episodes and movies never get stuck with missing titles or placeholder plots.
/// </summary>
internal static class ConsumetEpisodeFallbackEnricher
{
    private static readonly Regex YearSuffixRegex = new(@"\s*\((?<year>19\d{2}|20\d{2})\)\s*$", RegexOptions.Compiled);
    private static readonly Regex MovieNumNoiseRegex = new(@"\bmovie\s+\d+\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlTagRegex = new("<[^>]+>", RegexOptions.Compiled);

    internal static ExistingNfoHints? ReadExistingNfoHints(params string[] nfoPaths)
    {
        foreach (var path in nfoPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                var doc = XDocument.Load(path);
                var root = doc.Root;
                if (root == null)
                {
                    continue;
                }

                var title = root.Element("title")?.Value?.Trim();
                int? year = int.TryParse(root.Element("year")?.Value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) && y > 1900 ? y : null;
                var tvdb = root.Element("tvdbid")?.Value?.Trim()
                    ?? root.Elements("uniqueid").FirstOrDefault(e => string.Equals((string?)e.Attribute("type"), "tvdb", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                var tmdb = root.Element("tmdbid")?.Value?.Trim()
                    ?? root.Elements("uniqueid").FirstOrDefault(e => string.Equals((string?)e.Attribute("type"), "tmdb", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                var imdb = root.Element("imdbid")?.Value?.Trim()
                    ?? root.Element("imdb_id")?.Value?.Trim()
                    ?? root.Elements("uniqueid").FirstOrDefault(e => string.Equals((string?)e.Attribute("type"), "imdb", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                var tvmaze = root.Element("tvmazeid")?.Value?.Trim();

                return new ExistingNfoHints(title, year, tvdb, tmdb, imdb, tvmaze);
            }
            catch (Exception)
            {
                // Ignore malformed existing NFO; caller will re-enrich.
            }
        }

        return null;
    }

    internal static (string CleanTitle, int? PreferredYear) SplitYearFromTitle(string title)
    {
        var trimmed = (title ?? string.Empty).Trim();
        var m = YearSuffixRegex.Match(trimmed);
        if (m.Success && int.TryParse(m.Groups["year"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year))
        {
            return (trimmed[..m.Index].Trim(), year);
        }

        return (trimmed, null);
    }

    internal static string StripMovieNumberNoise(string title) =>
        Regex.Replace(MovieNumNoiseRegex.Replace(title, string.Empty), @"\s{2,}", " ").Trim();

    internal static string StripArcNoise(string title)
    {
        var cleaned = Regex.Replace(title ?? string.Empty, @"\s+(?:war of the .+? arc|.+? arc|second season|2nd season)\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? (title ?? string.Empty).Trim() : cleaned;
    }

    internal static JsonElement? SelectBestAniListCandidate(
        JsonElement mediaArray,
        string searchTitle,
        int? preferredYear,
        bool expectMovie)
    {
        if (mediaArray.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var normSearch = NormalizeKey(searchTitle);
        JsonElement? best = null;
        var bestScore = int.MinValue;

        foreach (var item in mediaArray.EnumerateArray())
        {
            var score = 0;
            var format = item.TryGetProperty("format", out var fmtEl) && fmtEl.ValueKind == JsonValueKind.String
                ? fmtEl.GetString()
                : null;

            if (expectMovie)
            {
                if (string.Equals(format, "MOVIE", StringComparison.OrdinalIgnoreCase)) score += 60;
                else if (string.Equals(format, "TV", StringComparison.OrdinalIgnoreCase)) score -= 40;
            }
            else
            {
                if (string.Equals(format, "TV", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(format, "TV_SHORT", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(format, "ONA", StringComparison.OrdinalIgnoreCase))
                {
                    score += 35;
                }
                else if (string.Equals(format, "MOVIE", StringComparison.OrdinalIgnoreCase))
                {
                    score -= 35;
                }
            }

            if (preferredYear.HasValue &&
                item.TryGetProperty("startDate", out var sdEl) &&
                sdEl.ValueKind == JsonValueKind.Object &&
                sdEl.TryGetProperty("year", out var yEl) &&
                yEl.TryGetInt32(out var yVal))
            {
                if (yVal == preferredYear.Value) score += 35;
                else if (Math.Abs(yVal - preferredYear.Value) <= 1) score += 10;
            }

            if (item.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.Object)
            {
                var en = tEl.TryGetProperty("english", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() : null;
                var rom = tEl.TryGetProperty("romaji", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
                var normEn = NormalizeKey(en);
                var normRom = NormalizeKey(rom);

                if ((!string.IsNullOrEmpty(normEn) && normEn == normSearch) ||
                    (!string.IsNullOrEmpty(normRom) && normRom == normSearch))
                {
                    score += 100;
                }
                else if ((!string.IsNullOrEmpty(normEn) && (normEn.Contains(normSearch, StringComparison.Ordinal) || normSearch.Contains(normEn, StringComparison.Ordinal))) ||
                         (!string.IsNullOrEmpty(normRom) && (normRom.Contains(normSearch, StringComparison.Ordinal) || normSearch.Contains(normRom, StringComparison.Ordinal))))
                {
                    score += 45;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = item.Clone();
            }
        }

        return best;
    }

    internal static async Task EnrichMissingEpisodesAsync(
        HttpClient httpClient,
        Dictionary<int, EnrichedEpisodeMeta> episodes,
        int targetSeason,
        string? searchTitle,
        ExistingNfoHints? hints,
        string? tvdbId,
        string? imdbId,
        int? malId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var effTvdb = !string.IsNullOrWhiteSpace(tvdbId) ? tvdbId : hints?.TvdbId;
        var effImdb = !string.IsNullOrWhiteSpace(imdbId) ? imdbId : hints?.ImdbId;
        var effTvMaze = hints?.TvMazeId;
        var needsEpisodes = episodes.Count == 0 || episodes.Values.Any(e =>
            string.IsNullOrWhiteSpace(e.Title) ||
            string.IsNullOrWhiteSpace(e.Overview) ||
            Services.AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(e.Title));

        if (!needsEpisodes)
        {
            return;
        }

        // 1. TVMaze: free, no auth, provides English episode titles + plots + airdates + images
        await TryEnrichFromTvMazeAsync(httpClient, episodes, targetSeason, effTvMaze, effTvdb, effImdb, searchTitle, logger, cancellationToken).ConfigureAwait(false);

        // 2. Jikan (MyAnimeList): fill any remaining missing/generic episode titles
        var stillMissingTitles = episodes.Count == 0 || episodes.Values.Any(e =>
            string.IsNullOrWhiteSpace(e.Title) || Services.AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(e.Title));
        if (stillMissingTitles && malId is > 0)
        {
            await TryEnrichFromJikanEpisodesAsync(httpClient, episodes, malId.Value, logger, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<string?> TryFetchJikanSynopsisAsync(
        HttpClient httpClient,
        int malId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (malId <= 0)
        {
            return null;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await httpClient.GetAsync($"https://api.jikan.moe/v4/anime/{malId}", cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("data", out var dataEl) &&
                dataEl.TryGetProperty("synopsis", out var synEl) &&
                synEl.ValueKind == JsonValueKind.String)
            {
                var syn = synEl.GetString()?.Trim();
                return string.IsNullOrWhiteSpace(syn) ? null : syn;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Jikan synopsis fallback failed for MAL {MalId}", malId);
        }

        return null;
    }

    private static async Task TryEnrichFromTvMazeAsync(
        HttpClient httpClient,
        Dictionary<int, EnrichedEpisodeMeta> episodes,
        int targetSeason,
        string? tvMazeId,
        string? tvdbId,
        string? imdbId,
        string? searchTitle,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            var resolvedId = tvMazeId;
            if (string.IsNullOrWhiteSpace(resolvedId) && !string.IsNullOrWhiteSpace(tvdbId))
            {
                resolvedId = await LookupTvMazeShowIdAsync(httpClient, $"https://api.tvmaze.com/lookup/shows?thetvdb={Uri.EscapeDataString(tvdbId)}", cts.Token).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(resolvedId) && !string.IsNullOrWhiteSpace(imdbId))
            {
                resolvedId = await LookupTvMazeShowIdAsync(httpClient, $"https://api.tvmaze.com/lookup/shows?imdb={Uri.EscapeDataString(imdbId)}", cts.Token).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(resolvedId) && !string.IsNullOrWhiteSpace(searchTitle))
            {
                var (clean, _) = SplitYearFromTitle(searchTitle);
                resolvedId = await LookupTvMazeShowIdAsync(httpClient, $"https://api.tvmaze.com/singlesearch/shows?q={Uri.EscapeDataString(clean)}", cts.Token).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(resolvedId))
            {
                return;
            }

            using var epResp = await httpClient.GetAsync($"https://api.tvmaze.com/shows/{Uri.EscapeDataString(resolvedId)}/episodes", cts.Token).ConfigureAwait(false);
            if (!epResp.IsSuccessStatusCode)
            {
                return;
            }

            using var doc = JsonDocument.Parse(await epResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var seasonWanted = targetSeason <= 0 ? 1 : targetSeason;
            foreach (var epEl in doc.RootElement.EnumerateArray())
            {
                var sNum = epEl.TryGetProperty("season", out var sEl) && sEl.TryGetInt32(out var sv) ? sv : 1;
                if (sNum != seasonWanted)
                {
                    continue;
                }

                if (!epEl.TryGetProperty("number", out var nEl) || !nEl.TryGetInt32(out var epNum) || epNum <= 0)
                {
                    continue;
                }

                var title = epEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString()?.Trim() : null;
                var summary = epEl.TryGetProperty("summary", out var sumEl) && sumEl.ValueKind == JsonValueKind.String
                    ? HtmlTagRegex.Replace(sumEl.GetString() ?? string.Empty, string.Empty).Trim()
                    : null;
                var airDate = epEl.TryGetProperty("airdate", out var adEl) && adEl.ValueKind == JsonValueKind.String ? adEl.GetString()?.Trim() : null;
                string? image = null;
                if (epEl.TryGetProperty("image", out var imgEl) && imgEl.ValueKind == JsonValueKind.Object)
                {
                    image = (imgEl.TryGetProperty("original", out var origEl) && origEl.ValueKind == JsonValueKind.String ? origEl.GetString() : null)
                        ?? (imgEl.TryGetProperty("medium", out var medEl) && medEl.ValueKind == JsonValueKind.String ? medEl.GetString() : null);
                }

                double? rating = epEl.TryGetProperty("rating", out var rEl) &&
                                 rEl.ValueKind == JsonValueKind.Object &&
                                 rEl.TryGetProperty("average", out var avgEl) &&
                                 avgEl.TryGetDouble(out var avg) && avg > 0
                    ? Math.Round(avg, 1)
                    : null;

                MergeEpisodeMeta(episodes, epNum, title, summary, airDate, image, rating);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "TVMaze episode fallback failed for {Title}", searchTitle);
        }
    }

    private static async Task<string?> LookupTvMazeShowIdAsync(HttpClient httpClient, string url, CancellationToken ct)
    {
        using var resp = await httpClient.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return doc.RootElement.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var idVal) && idVal > 0
            ? idVal.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private static async Task TryEnrichFromJikanEpisodesAsync(
        HttpClient httpClient,
        Dictionary<int, EnrichedEpisodeMeta> episodes,
        int malId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            for (var page = 1; page <= 3; page++)
            {
                using var resp = await httpClient.GetAsync($"https://api.jikan.moe/v4/anime/{malId}/episodes?page={page}", cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    break;
                }

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
                if (!doc.RootElement.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
                {
                    break;
                }

                foreach (var epEl in dataEl.EnumerateArray())
                {
                    if (!epEl.TryGetProperty("mal_id", out var idEl) || !idEl.TryGetInt32(out var epNum) || epNum <= 0)
                    {
                        continue;
                    }

                    var title = epEl.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString()?.Trim() : null;
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        title = epEl.TryGetProperty("title_romanji", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString()?.Trim() : null;
                    }

                    var aired = epEl.TryGetProperty("aired", out var aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(aired) && aired.Length >= 10)
                    {
                        aired = aired[..10];
                    }

                    double? score = epEl.TryGetProperty("score", out var sEl) && sEl.TryGetDouble(out var sc) && sc > 0 ? Math.Round(sc * 2.0, 1) : null;
                    MergeEpisodeMeta(episodes, epNum, title, null, aired, null, score);
                }

                var hasNext = doc.RootElement.TryGetProperty("pagination", out var pEl) &&
                              pEl.TryGetProperty("has_next_page", out var hnEl) &&
                              hnEl.ValueKind == JsonValueKind.True;
                if (!hasNext)
                {
                    break;
                }

                await Task.Delay(350, cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Jikan episode fallback failed for MAL {MalId}", malId);
        }
    }

    private static void MergeEpisodeMeta(
        Dictionary<int, EnrichedEpisodeMeta> episodes,
        int epNum,
        string? title,
        string? overview,
        string? airDate,
        string? imageUrl,
        double? rating)
    {
        if (!episodes.TryGetValue(epNum, out var existing))
        {
            episodes[epNum] = new EnrichedEpisodeMeta(title, overview, airDate, imageUrl, rating);
            return;
        }

        var mergedTitle = !string.IsNullOrWhiteSpace(existing.Title) && !Services.AnimeNfoBuilder.IsGenericOrBrokenEpisodeTitle(existing.Title)
            ? existing.Title
            : (!string.IsNullOrWhiteSpace(title) ? title : existing.Title);
        var mergedOverview = !string.IsNullOrWhiteSpace(existing.Overview) ? existing.Overview : overview;
        var mergedAirDate = !string.IsNullOrWhiteSpace(existing.AirDate) ? existing.AirDate : airDate;
        var mergedImage = !string.IsNullOrWhiteSpace(existing.ImageUrl) ? existing.ImageUrl : imageUrl;
        var mergedRating = existing.Rating ?? rating;

        episodes[epNum] = new EnrichedEpisodeMeta(mergedTitle, mergedOverview, mergedAirDate, mergedImage, mergedRating);
    }

    private static readonly string[] RealVideoExtensions = { ".mkv", ".mp4", ".avi", ".m4v", ".ts", ".webm" };

    internal static HashSet<(int Season, int Episode)> GetSeasonRealVideoEpisodes(string seasonDir)
    {
        var result = new HashSet<(int, int)>();
        if (string.IsNullOrWhiteSpace(seasonDir) || !Directory.Exists(seasonDir))
        {
            return result;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(seasonDir))
            {
                var ext = Path.GetExtension(file);
                if (!RealVideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var m = Regex.Match(Path.GetFileName(file), @"S0*(?<s >\d+)E0*(?<e>\d+)(?!\d)".Replace(" ", string.Empty), RegexOptions.IgnoreCase);
                if (m.Success &&
                    int.TryParse(m.Groups["s"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sNum) &&
                    int.TryParse(m.Groups["e"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eNum))
                {
                    result.Add((sNum, eNum));
                }
            }
        }
        catch (IOException)
        {
            // Ignore transient FUSE/rclone mount errors so sync remains independent of Google Drive availability.
        }

        return result;
    }

    internal static bool HasRealVideoFileForEpisode(string seasonDir, int seasonNumber, int episodeNumber)
    {
        if (string.IsNullOrWhiteSpace(seasonDir) || !Directory.Exists(seasonDir))
        {
            return false;
        }

        var epPattern = new Regex($@"S0*{seasonNumber}E0*{episodeNumber}(?!\d)", RegexOptions.IgnoreCase);
        foreach (var file in Directory.EnumerateFiles(seasonDir))
        {
            var ext = Path.GetExtension(file);
            if (RealVideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) &&
                epPattern.IsMatch(Path.GetFileName(file)))
            {
                return true;
            }
        }

        return false;
    }

    internal static void CleanupDuplicateEpisodeFiles(
        string seasonDir,
        int seasonNumber,
        int episodeNumber,
        string keepFileNameBase,
        bool splitMulti)
    {
        if (string.IsNullOrWhiteSpace(seasonDir) || !Directory.Exists(seasonDir))
        {
            return;
        }

        var epPattern = new Regex(
            $@"S0*{seasonNumber}E0*{episodeNumber}(?!\d)",
            RegexOptions.IgnoreCase);

        var allowed = splitMulti
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                $"{keepFileNameBase} - [English (Dub)].strm",
                $"{keepFileNameBase} - [Japanese (Sub)].strm"
            }
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                $"{keepFileNameBase}.strm"
            };

        foreach (var strm in Directory.EnumerateFiles(seasonDir, "*.strm"))
        {
            var name = Path.GetFileName(strm);
            if (!epPattern.IsMatch(name) || allowed.Contains(name))
            {
                continue;
            }

            try
            {
                File.Delete(strm);
                var nfo = Path.ChangeExtension(strm, ".nfo");
                if (File.Exists(nfo)) File.Delete(nfo);
                var thumb = Path.Combine(seasonDir, Path.GetFileNameWithoutExtension(strm) + "-thumb.jpg");
                if (File.Exists(thumb)) File.Delete(thumb);
            }
            catch (Exception)
            {
                // Ignore transient file lock; next sync will retry.
            }
        }
    }

    /// <summary>
    /// Removes stale duplicate movie pointers (.strm + sibling .nfo) from a movie folder so only the
    /// canonical file name stays behind. Raw provider titles and slug-based names otherwise accumulate
    /// one extra copy on every sync and show up as duplicate movies in Jellyfin.
    /// </summary>
    internal static void CleanupDuplicateMovieFiles(string movieDir, string keepFileNameBase)
    {
        if (string.IsNullOrWhiteSpace(movieDir) || string.IsNullOrWhiteSpace(keepFileNameBase) || !Directory.Exists(movieDir))
        {
            return;
        }

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{keepFileNameBase}.strm",
            $"{keepFileNameBase} - [English (Dub)].strm",
            $"{keepFileNameBase} - [Japanese (Sub)].strm",
            "movie.strm",
            "trailer.strm"
        };

        foreach (var strm in Directory.EnumerateFiles(movieDir, "*.strm"))
        {
            var name = Path.GetFileName(strm);
            if (allowed.Contains(name))
            {
                continue;
            }

            try
            {
                File.Delete(strm);
                var nfo = Path.ChangeExtension(strm, ".nfo");
                if (File.Exists(nfo)) File.Delete(nfo);
            }
            catch (Exception)
            {
                // Ignore transient file lock; next sync will retry.
            }
        }
    }

    private static string NormalizeKey(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}
