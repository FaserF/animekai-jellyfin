using System.Globalization;
using System.Security;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Controllers;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Integrates Direct Anime (AniList + HiAnime/AnimeGG/AnimeHeaven) and Direct Movies/TV (TMDB + 7-source FilmSources)
/// with StreamHub's Newznab indexer, SABnzbd download emulation, and Seerr request fulfillment.
/// </summary>
internal static class DirectArrHelper
{
    public static string BuildSignedDirectAnimeUrl(PluginConfiguration config, int aniListId, decimal episodeNumber, string? publicBaseOverride = null)
    {
        var pubBase = !string.IsNullOrWhiteSpace(publicBaseOverride) ? publicBaseOverride.TrimEnd('/') : ResolvePublicBase(config);
        var exp = DateTimeOffset.UtcNow.AddYears(10).ToUnixTimeSeconds();
        var epStr = episodeNumber.ToString(CultureInfo.InvariantCulture);
        var idStr = aniListId.ToString(CultureInfo.InvariantCulture);
        var path = $"/StreamHub/DirectStream/anime?aniListId={aniListId}&ep={Uri.EscapeDataString(epStr)}";
        if (string.IsNullOrWhiteSpace(config.StreamSigningSecret))
        {
            return $"{pubBase}{path}";
        }

        var sig = DirectStreamController.SignPayload(config, "direct-anime", epStr, idStr, exp);
        return $"{pubBase}{path}&exp={exp}&sig={sig}";
    }

    public static string BuildSignedDirectFilmUrl(PluginConfiguration config, int tmdbId, bool isMovie, int season, int episodeNumber, string? publicBaseOverride = null)
    {
        var pubBase = !string.IsNullOrWhiteSpace(publicBaseOverride) ? publicBaseOverride.TrimEnd('/') : ResolvePublicBase(config);
        var exp = DateTimeOffset.UtcNow.AddYears(10).ToUnixTimeSeconds();
        var kind = isMovie ? "movie" : "tv";
        var epKey = isMovie ? "movie" : $"{season}:{episodeNumber}";
        var idStr = tmdbId.ToString(CultureInfo.InvariantCulture);
        var path = $"/StreamHub/DirectStream/film?tmdbId={tmdbId}&kind={kind}&season={season}&ep={episodeNumber}";
        if (string.IsNullOrWhiteSpace(config.StreamSigningSecret))
        {
            return $"{pubBase}{path}";
        }

        var sig = DirectStreamController.SignPayload(config, "direct-film", epKey, idStr, exp);
        return $"{pubBase}{path}&exp={exp}&sig={sig}";
    }

    public static async Task<List<XElement>> SearchDirectNewznabItemsAsync(
        bool isMovie,
        string resolvedQuery,
        string? tvdbId,
        string? imdbId,
        string? tmdbId,
        int? season,
        int? episode,
        string requestBaseUrl,
        string apiKey,
        PluginConfiguration config,
        AniListCatalog? aniList,
        TmdbCatalog? tmdb,
        Func<string, string, string, string, int, int, string?, string?, string?, XElement> buildRssItem,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var results = new List<XElement>();
        if (!config.Streaming.EnableStreamingChannels)
        {
            return results;
        }

        var baseTrimmed = requestBaseUrl.TrimEnd('/');
        if (!isMovie && SourceRegistry.AnyEnabled && aniList is not null && !string.IsNullOrWhiteSpace(resolvedQuery))
        {
            try
            {
                var page = await aniList.BrowseAsync("search", 1, cancellationToken, resolvedQuery).ConfigureAwait(false);
                var sNum = season ?? 1;
                foreach (var a in page.Items.Take(3))
                {
                    var idStr = a.Id.ToString(CultureInfo.InvariantCulture);
                    if (!episode.HasValue)
                    {
                        var packToken = NewznabIndexerService.EncodeToken(new NzbPayloadToken(
                            "direct-anime", "anilist", idStr, a.Title, "0", sNum, 0, tmdbId, tvdbId, imdbId, false));
                        var packTitle = $"[StreamHub-Direct] {SanitizeTitle(a.Title)} - S{sNum:D2} [1080p][WEB-DL][Sub]";
                        var packUrl = $"{baseTrimmed}/StreamHub/Newznab?t=get&id={Uri.EscapeDataString(packToken)}&apikey={Uri.EscapeDataString(apiKey)}";
                        results.Add(buildRssItem(packTitle, packUrl, packToken, "5070", sNum, 1, tvdbId, imdbId, tmdbId));
                    }

                    var epNum = episode ?? 1;
                    var token = NewznabIndexerService.EncodeToken(new NzbPayloadToken(
                        "direct-anime", "anilist", idStr, a.Title, epNum.ToString(CultureInfo.InvariantCulture), sNum, epNum, tmdbId, tvdbId, imdbId, false));
                    var releaseTitle = $"[StreamHub-Direct] {SanitizeTitle(a.Title)} - S{sNum:D2}E{epNum:D2} [1080p][WEB-DL][Sub]";
                    var downloadUrl = $"{baseTrimmed}/StreamHub/Newznab?t=get&id={Uri.EscapeDataString(token)}&apikey={Uri.EscapeDataString(apiKey)}";
                    results.Add(buildRssItem(releaseTitle, downloadUrl, token, "5070", sNum, epNum, tvdbId, imdbId, tmdbId));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Direct Anime Newznab search failed for '{Query}'", resolvedQuery);
            }
        }

        if (FilmChannel.IsAvailable && tmdb is not null)
        {
            try
            {
                var targetKind = isMovie ? FilmKind.Movie : FilmKind.Tv;
                var candidates = new List<Film>();
                if (int.TryParse(tmdbId, out var numericTmdbId) && numericTmdbId > 0)
                {
                    try
                    {
                        candidates.Add(await tmdb.GetAsync(targetKind, numericTmdbId, cancellationToken).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogDebug(ex, "Direct TMDB ID lookup failed for {TmdbId}", numericTmdbId);
                    }
                }

                if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(resolvedQuery))
                {
                    var page = await tmdb.BrowseAsync("search", 1, cancellationToken, resolvedQuery).ConfigureAwait(false);
                    candidates.AddRange(page.Items.Where(x => x.Kind == targetKind).Take(3));
                }

                var sNum = season ?? 1;
                var epNum = episode ?? 1;
                var cat = isMovie ? "2040" : "5040";
                foreach (var f in candidates)
                {
                    var idStr = f.Id.ToString(CultureInfo.InvariantCulture);
                    var token = NewznabIndexerService.EncodeToken(new NzbPayloadToken(
                        "direct-film", "tmdb", idStr, f.Title, idStr, sNum, epNum, idStr, tvdbId, imdbId, isMovie));
                    var yearSuffix = f.Year.HasValue ? $" ({f.Year.Value})" : string.Empty;
                    var epPart = isMovie ? string.Empty : $" - S{sNum:D2}E{epNum:D2}";
                    var releaseTitle = $"[StreamHub-Direct] {SanitizeTitle(f.Title)}{yearSuffix}{epPart} [1080p][WEB-DL][Multi-Sub]";
                    var downloadUrl = $"{baseTrimmed}/StreamHub/Newznab?t=get&id={Uri.EscapeDataString(token)}&apikey={Uri.EscapeDataString(apiKey)}";
                    results.Add(buildRssItem(releaseTitle, downloadUrl, token, cat, sNum, epNum, tvdbId, imdbId, idStr));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Direct Film Newznab search failed for '{Query}'", resolvedQuery);
            }
        }

        return results;
    }

    public static async Task<(string TargetDir, int EpisodesWritten)> FulfillDirectAnimeAsync(
        int aniListId,
        string fallbackTitle,
        int season,
        int? specificEpisode,
        string storageRoot,
        AniListCatalog aniList,
        SourceRegistry sourceRegistry,
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var anime = await aniList.GetAsync(aniListId, cancellationToken).ConfigureAwait(false);
        var title = string.IsNullOrWhiteSpace(anime.Title) ? fallbackTitle : anime.Title;
        var safeTitle = SanitizePath(title);
        var tvRoot = AnimeStorageLinker.ResolveTvStorageRoot(storageRoot);
        var showDir = Path.Combine(tvRoot, safeTitle);
        var seasonDir = Path.Combine(showDir, $"Season {Math.Max(1, season):D2}");
        Directory.CreateDirectory(seasonDir);

        var tvshowNfo = Path.Combine(showDir, "tvshow.nfo");
        if (!File.Exists(tvshowNfo))
        {
            var nfo = $"<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<tvshow>\n  <title>{SecurityElement.Escape(title)}</title>\n  <anilistid>{aniListId}</anilistid>\n</tvshow>\n";
            await File.WriteAllTextAsync(tvshowNfo, nfo, cancellationToken).ConfigureAwait(false);
        }

        var written = 0;
        var episodeNumbers = new List<decimal>();
        if (specificEpisode is > 0)
        {
            episodeNumbers.Add(specificEpisode.Value);
        }
        else
        {
            var matches = await sourceRegistry.SearchAsync(anime, cancellationToken).ConfigureAwait(false);
            foreach (var m in matches)
            {
                if (m.Titles.Count == 0)
                {
                    continue;
                }

                try
                {
                    var sourceKey = SourceRegistry.Key(m.Id, m.Titles[0].Id);
                    var eps = await sourceRegistry.EpisodesAsync(sourceKey, anime, cancellationToken).ConfigureAwait(false);
                    if (eps.Count > 0)
                    {
                        episodeNumbers.AddRange(eps.Select(e => e.Number).Distinct().OrderBy(n => n));
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Episode listing failed for {Site} during fulfillment", m.Id);
                }
            }

            if (episodeNumbers.Count == 0 && anime.AvailableEpisodes is > 0)
            {
                for (var i = 1; i <= anime.AvailableEpisodes.Value; i++)
                {
                    episodeNumbers.Add(i);
                }
            }
        }

        foreach (var epNum in episodeNumbers)
        {
            var epLabel = epNum % 1 == 0
                ? $"E{((int)epNum):D2}"
                : $"E{epNum.ToString("00.#", CultureInfo.InvariantCulture)}";
            var strmPath = Path.Combine(seasonDir, $"{safeTitle} - S{Math.Max(1, season):D2}{epLabel}.strm");
            var streamUrl = BuildSignedDirectAnimeUrl(config, aniListId, epNum);
            await File.WriteAllTextAsync(strmPath, streamUrl, cancellationToken).ConfigureAwait(false);
            written++;
        }

        return (seasonDir, written);
    }

    public static async Task<string> FulfillDirectFilmAsync(
        NzbPayloadToken payload,
        TmdbCatalog? tmdb,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var tmdbId = int.TryParse(payload.ShowSlug, out var parsed) ? parsed : 0;
        var title = payload.ShowTitle;
        int? year = null;
        if (tmdb is not null && tmdbId > 0)
        {
            try
            {
                var film = await tmdb.GetAsync(payload.IsMovie ? FilmKind.Movie : FilmKind.Tv, tmdbId, cancellationToken).ConfigureAwait(false);
                title = string.IsNullOrWhiteSpace(film.Title) ? title : film.Title;
                year = film.Year;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        var safeTitle = SanitizePath(year.HasValue && payload.IsMovie ? $"{title} ({year.Value})" : title);
        string targetDir;
        string strmFile;
        if (payload.IsMovie)
        {
            var moviesRoot = string.IsNullOrWhiteSpace(config.MoviesStoragePath) ? "/data/streams/movies" : config.MoviesStoragePath;
            targetDir = Path.Combine(moviesRoot, safeTitle);
            Directory.CreateDirectory(targetDir);
            strmFile = Path.Combine(targetDir, $"{safeTitle}.strm");
            var nfoPath = Path.Combine(targetDir, $"{safeTitle}.nfo");
            if (!File.Exists(nfoPath))
            {
                var nfo = $"<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <title>{SecurityElement.Escape(title)}</title>\n  <tmdbid>{tmdbId}</tmdbid>\n</movie>\n";
                await File.WriteAllTextAsync(nfoPath, nfo, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            var tvRoot = string.IsNullOrWhiteSpace(config.TvStoragePath) ? "/data/streams/tv" : config.TvStoragePath;
            var showDir = Path.Combine(tvRoot, safeTitle);
            targetDir = Path.Combine(showDir, $"Season {Math.Max(1, payload.Season):D2}");
            Directory.CreateDirectory(targetDir);
            strmFile = Path.Combine(targetDir, $"{safeTitle} - S{Math.Max(1, payload.Season):D2}E{Math.Max(1, payload.Episode):D2}.strm");
        }

        var url = BuildSignedDirectFilmUrl(config, tmdbId, payload.IsMovie, payload.Season, payload.Episode);
        await File.WriteAllTextAsync(strmFile, url, cancellationToken).ConfigureAwait(false);
        return targetDir;
    }

    private static string ResolvePublicBase(PluginConfiguration config)
    {
        var pubBase = (config.PublicServerUrl ?? string.Empty).TrimEnd('/');
        return string.IsNullOrEmpty(pubBase) ? "http://127.0.0.1:8096" : pubBase;
    }

    private static string SanitizeTitle(string raw) =>
        string.IsNullOrWhiteSpace(raw) ? "Unknown" : raw.Replace("[", "(").Replace("]", ")").Trim();

    private static string SanitizePath(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }
}
