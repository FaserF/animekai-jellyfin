using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Jellyfin.Plugin.StreamHub.Providers.Misc;
using Jellyfin.Plugin.StreamHub.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// Signed playback endpoint for .strm files generated from Direct Anime and Direct Movies/TV providers.
/// </summary>
[ApiController]
[Route("StreamHub/DirectStream")]
public sealed class DirectStreamController(
    AniListCatalog aniList,
    SourceRegistry animeSources,
    TmdbCatalog tmdb,
    FilmSources filmSources,
    StreamRelay relay,
    IEnumerable<IMiscVideoProvider> miscProviders,
    ILogger<DirectStreamController> logger) : ControllerBase
{
    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    [HttpGet("anime")]
    [HttpHead("anime")]
    [AllowAnonymous]
    public async Task<IActionResult> StreamAnimeAsync(
        [FromQuery] int aniListId,
        [FromQuery] decimal ep = 1,
        [FromQuery] long exp = 0,
        [FromQuery] string sig = "",
        CancellationToken cancellationToken = default)
    {
        var epStr = ep.ToString(CultureInfo.InvariantCulture);
        if (aniListId <= 0 || !MovieTvController.VerifySignature(Config, "direct-anime", epStr, aniListId.ToString(CultureInfo.InvariantCulture), exp, sig))
        {
            return StatusCode(StatusCodes.Status401Unauthorized, "Unauthorized: invalid or expired stream signature.");
        }

        if (!Config.Streaming.EnableStreamingChannels || !SourceRegistry.AnyEnabled)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Direct Anime sources are disabled.");
        }

        var preferEng = string.Equals(Config.ConsumetPreferredAudio, "dub", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Config.ConsumetPreferredAudio, "en", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Config.RecommendationDefaultLanguage, "en_dub", StringComparison.OrdinalIgnoreCase);
        var cacheKey = $"anime_{aniListId}_{epStr}_{(preferEng ? "dub" : "sub")}";

        var cachedResult = await TryServeCachedOrHeadAsync(cacheKey, cancellationToken).ConfigureAwait(false);
        if (cachedResult is not null)
        {
            return cachedResult;
        }

        Anime resolvedAnime;
        try
        {
            resolvedAnime = await aniList.GetAsync(aniListId, cancellationToken).ConfigureAwait(false);
        }
        catch (RateLimitedException ex)
        {
            var cachedAnime = aniList.Cached(aniListId);
            if (cachedAnime is null)
            {
                return UpstreamRateLimited(ex, $"anime:{aniListId}:ep{ep}");
            }

            resolvedAnime = cachedAnime;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException or TimeoutException or OperationCanceledException)
        {
            var cachedAnime = aniList.Cached(aniListId);
            if (cachedAnime is null)
            {
                return MapUpstreamError(ex, $"anime:{aniListId}:ep{ep}");
            }

            resolvedAnime = cachedAnime;
        }

        var resolvedEp = ep;
        var (resolved, resolvedSiteId, resolvedEpKey) = await TryResolveEpisodeAcrossSourcesAsync(resolvedAnime, resolvedEp, cancellationToken).ConfigureAwait(false);

        // Automatic split-cour / sequel resolution (e.g. S02E13..E24 stored against Part 1's AniList ID).
        if (resolved is null && !cancellationToken.IsCancellationRequested)
        {
            var currentId = aniListId;
            var remainingEp = ep;
            for (var hop = 0; hop < 4 && resolved is null && !cancellationToken.IsCancellationRequested; hop++)
            {
                try
                {
                    var (sequelId, currentEpisodes) = await aniList.GetSequelAsync(currentId, cancellationToken).ConfigureAwait(false);
                    var count = currentEpisodes is > 0 ? currentEpisodes.Value : 0;
                    if (sequelId is not > 0 || count <= 0 || remainingEp <= count)
                    {
                        break;
                    }

                    remainingEp -= count;
                    currentId = sequelId.Value;
                    resolvedAnime = await aniList.GetAsync(currentId, cancellationToken).ConfigureAwait(false);
                    resolvedEp = remainingEp;
                    logger.LogInformation(
                        "DirectStream split-cour fallback: aniListId={OrigId} ep={OrigEp} -> sequel aniListId={SeqId} ep={SeqEp}",
                        aniListId,
                        ep,
                        currentId,
                        resolvedEp);
                    (resolved, resolvedSiteId, resolvedEpKey) = await TryResolveEpisodeAcrossSourcesAsync(resolvedAnime, resolvedEp, cancellationToken).ConfigureAwait(false);
                }
                catch (RateLimitedException ex)
                {
                    logger.LogWarning("DirectStream sequel lookup rate-limited for {CurrentId}: {Msg}", currentId, ex.Message);
                    break;
                }
                catch (Exception ex) when (ex is ProviderException or HttpRequestException or TimeoutException or OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return StatusCode(499);
                    }

                    logger.LogWarning(ex, "DirectStream sequel hop failed for {CurrentId}", currentId);
                    break;
                }
            }
        }

        if (resolved is null || resolvedSiteId is null || resolvedEpKey is null)
        {
            return NotFound("No playable stream found across enabled direct anime sources.");
        }

        var ticket = relay.Create(
            Guid.Empty,
            resolved,
            ct => animeSources.ResolveAsync(resolvedEpKey, ct),
            () => Config.Streaming.EnableStreamingChannels && SourceRegistry.AnyEnabled);

        Playback? dubTicket = null;
        try
        {
            using var dubCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dubCts.CancelAfter(TimeSpan.FromSeconds(8));
            var dubPlayback = await animeSources.TryResolveDubAsync(resolvedAnime, resolvedEp, resolvedEpKey, dubCts.Token).ConfigureAwait(false);
            var dubResolved = dubPlayback?.Videos.FirstOrDefault();
            if (dubResolved is not null && dubPlayback is not null)
            {
                var dubKey = dubPlayback.Key;
                dubTicket = relay.Create(
                    Guid.Empty,
                    dubResolved,
                    ct => animeSources.ResolveDubAsync(dubKey, ct),
                    () => Config.Streaming.EnableStreamingChannels && SourceRegistry.AnyEnabled);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Direct anime dub resolution skipped for {AniListId} ep {Ep}", resolvedAnime.Id, resolvedEp);
        }

        return await ServeCachedOrLiveAsync(
            cacheKey,
            ticket,
            resolved,
            $"anime:{resolvedAnime.Id}:ep{resolvedEp} (req {aniListId}:ep{ep}) via {resolvedSiteId}",
            cancellationToken,
            dubTicket,
            preferEng && dubTicket is not null,
            audioLang: "jpn").ConfigureAwait(false);
    }

    private async Task<(ResolvedVideo? Video, string? SiteId, string? EpisodeKey)> TryResolveEpisodeAcrossSourcesAsync(
        Anime anime,
        decimal ep,
        CancellationToken cancellationToken)
    {
        var siteMatches = await animeSources.SearchAsync(anime, cancellationToken).ConfigureAwait(false);
        foreach (var match in siteMatches)
        {
            if (match.Titles.Count == 0)
            {
                continue;
            }

            try
            {
                var sourceKey = SourceRegistry.Key(match.Id, match.Titles[0].Id);
                var eps = await animeSources.EpisodesAsync(sourceKey, anime, cancellationToken).ConfigureAwait(false);
                var target = eps.FirstOrDefault(e => e.Number == ep) ?? eps.FirstOrDefault(e => Math.Truncate(e.Number) == Math.Truncate(ep));
                if (target is null)
                {
                    continue;
                }

                var epKey = SourceRegistry.Key(match.Id, target.Id);
                var playback = await animeSources.ResolveWithFallbackAsync(anime, target.Number, epKey, cancellationToken).ConfigureAwait(false);
                var resolved = playback.Videos.FirstOrDefault();
                if (resolved is not null)
                {
                    return (resolved, match.Id, playback.Key);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Direct anime resolution failed on {Site} for {AniListId} ep {Ep}", match.Id, anime.Id, ep);
            }
        }

        return (null, null, null);
    }

    [HttpGet("film")]
    [HttpHead("film")]
    [AllowAnonymous]
    public async Task<IActionResult> StreamFilmAsync(
        [FromQuery] int tmdbId,
        [FromQuery] string kind = "movie",
        [FromQuery] int season = 1,
        [FromQuery] int ep = 1,
        [FromQuery] long exp = 0,
        [FromQuery] string sig = "",
        CancellationToken cancellationToken = default)
    {
        var filmKind = string.Equals(kind, "tv", StringComparison.OrdinalIgnoreCase) ? FilmKind.Tv : FilmKind.Movie;
        var epKey = filmKind == FilmKind.Movie ? "movie" : $"{season}:{ep}";
        if (tmdbId <= 0 || !MovieTvController.VerifySignature(Config, "direct-film", epKey, tmdbId.ToString(CultureInfo.InvariantCulture), exp, sig))
        {
            return StatusCode(StatusCodes.Status401Unauthorized, "Unauthorized: invalid or expired stream signature.");
        }

        if (!Config.Streaming.EnableStreamingChannels || !FilmChannel.IsAvailable)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Direct Movies/TV channel is disabled or TMDB key is missing.");
        }

        var cacheKey = $"film_{tmdbId}_{epKey}";
        var cachedResult = await TryServeCachedOrHeadAsync(cacheKey, cancellationToken).ConfigureAwait(false);
        if (cachedResult is not null)
        {
            return cachedResult;
        }

        Film film;
        IReadOnlyList<FilmVersion> versions;
        try
        {
            film = await tmdb.GetAsync(filmKind, tmdbId, cancellationToken).ConfigureAwait(false);
            versions = await filmSources.ResolveAllAsync(
                film,
                filmKind == FilmKind.Tv ? season : null,
                filmKind == FilmKind.Tv ? ep : null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (RateLimitedException ex)
        {
            return UpstreamRateLimited(ex, $"film:{tmdbId}:{epKey}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException or TimeoutException or OperationCanceledException)
        {
            return MapUpstreamError(ex, $"film:{tmdbId}:{epKey}");
        }

        var ranked = FilmSources.Rank(versions, FilmSources.MaxHeight, FilmSources.PreferH264);
        var resolved = ranked.SelectMany(v => v.Videos).FirstOrDefault();
        if (resolved is null)
        {
            return NotFound("No playable stream found across enabled direct film sources.");
        }

        var ticket = relay.Create(
            Guid.Empty,
            resolved,
            async ct => (await filmSources.ResolveAllAsync(film, filmKind == FilmKind.Tv ? season : null, filmKind == FilmKind.Tv ? ep : null, ct).ConfigureAwait(false)).SelectMany(v => v.Videos).ToArray(),
            () => Config.Streaming.EnableStreamingChannels && FilmChannel.IsAvailable,
            filmQuality: true);
        return await ServeCachedOrLiveAsync(cacheKey, ticket, resolved, $"film:{tmdbId}:{epKey}", cancellationToken).ConfigureAwait(false);
    }

    private ObjectResult UpstreamRateLimited(RateLimitedException ex, string label)
    {
        var retrySec = Math.Clamp((int)Math.Ceiling((ex.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds), 5, 120);
        Response.Headers["Retry-After"] = retrySec.ToString(CultureInfo.InvariantCulture);
        logger.LogWarning("DirectStream rate-limited for {Label}; returning Retry-After={Retry}s", label, retrySec);
        return StatusCode(StatusCodes.Status429TooManyRequests, $"Upstream rate limited; retry after {retrySec}s.");
    }

    private ObjectResult MapUpstreamError(Exception ex, string label)
    {
        if (ex is TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("DirectStream upstream timeout for {Label}: {Msg}", label, ex.Message);
            return StatusCode(StatusCodes.Status504GatewayTimeout, "Upstream streaming source timed out.");
        }

        logger.LogWarning(ex, "DirectStream upstream error for {Label}", label);
        return StatusCode(StatusCodes.Status502BadGateway, "Upstream streaming source returned an error.");
    }

    internal static string SignPayload(PluginConfiguration config, string provider, string episodeId, string mediaId, long exp)
    {
        var payload = $"{provider}:{episodeId}:{mediaId}:{exp}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config.StreamSigningSecret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private async Task<IActionResult?> TryServeCachedOrHeadAsync(string cacheKey, CancellationToken cancellationToken)
    {
        Response.Headers["Access-Control-Allow-Origin"] = "*";
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        var cachePath = DirectMkvCacheHelper.GetCachePath(cacheKey);
        if (System.IO.File.Exists(cachePath))
        {
            if (await MkvDualAudioHelper.ValidateMkvVideoDurationAsync(cachePath, null, logger, cancellationToken).ConfigureAwait(false))
            {
                MkvDualAudioHelper.Touch(cachePath);
                return PhysicalFile(cachePath, "video/x-matroska", enableRangeProcessing: true);
            }

            try { System.IO.File.Delete(cachePath); } catch (IOException) { /* busy */ }
        }

        if (HttpMethods.IsHead(Request.Method))
        {
            Response.ContentType = "video/x-matroska";
            Response.Headers["Accept-Ranges"] = "none";
            return Ok();
        }

        var inProgress = DirectMkvCacheHelper.GetInProgressTask(cacheKey);
        var isNonZeroRange = IsNonZeroRangeRequest();
        if (inProgress is not null)
        {
            var waitSeconds = isNonZeroRange ? 45 : 8;
            try
            {
                var done = await Task.WhenAny(inProgress, Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken)).ConfigureAwait(false);
                if (done == inProgress)
                {
                    var readyPath = await inProgress.ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(readyPath) && System.IO.File.Exists(readyPath))
                    {
                        return PhysicalFile(readyPath, "video/x-matroska", enableRangeProcessing: true);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return StatusCode(499);
            }

            if (isNonZeroRange)
            {
                Response.Headers["Accept-Ranges"] = "none";
                return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }
        }

        return null;
    }

    private bool IsNonZeroRangeRequest()
    {
        if (!Request.Headers.TryGetValue("Range", out var rangeValues))
        {
            return false;
        }

        var rangeStr = rangeValues.ToString();
        return rangeStr.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) &&
               !rangeStr.StartsWith("bytes=0-", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IActionResult> ServeCachedOrLiveAsync(
        string cacheKey,
        Playback ticket,
        ResolvedVideo resolved,
        string label,
        CancellationToken cancellationToken,
        Playback? dubTicket = null,
        bool preferEng = false,
        string? audioLang = null)
    {
        var cachePath = DirectMkvCacheHelper.GetCachePath(cacheKey);
        var partPath = $"{cachePath}.part";

        var syncDecision = dubTicket is not null
            ? await DirectMkvCacheHelper.ResolveDualAudioSyncAsync(ticket, dubTicket, preferEng, label, logger, cancellationToken).ConfigureAwait(false)
            : new DirectMkvCacheHelper.DualAudioSyncDecision(UseDubVideo: false, IncludeAltAudio: false, SubDurationSec: null, DubDurationSec: null);

        List<string> BuildDiskArgs() =>
            DirectMkvCacheHelper.BuildFfmpegArgs(
                ticket,
                resolved,
                dubTicket,
                preferEng,
                audioLang,
                partPath,
                isPipe: false,
                useDubVideo: syncDecision.UseDubVideo,
                includeAltAudio: syncDecision.IncludeAltAudio);

        if (IsNonZeroRangeRequest())
        {
            var rangeRemuxTask = DirectMkvCacheHelper.StartOrJoinBackgroundRemux(cacheKey, BuildDiskArgs, logger);
            try
            {
                var completed = await Task.WhenAny(rangeRemuxTask, Task.Delay(TimeSpan.FromSeconds(45), cancellationToken)).ConfigureAwait(false);
                if (completed == rangeRemuxTask)
                {
                    var readyPath = await rangeRemuxTask.ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(readyPath) && System.IO.File.Exists(readyPath))
                    {
                        return PhysicalFile(readyPath, "video/x-matroska", enableRangeProcessing: true);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return StatusCode(499);
            }

            Response.Headers["Accept-Ranges"] = "none";
            return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "video/x-matroska";
        Response.Headers["Accept-Ranges"] = "none";

        await DirectMkvCacheHelper.StreamLiveAsync(
            includeDub => DirectMkvCacheHelper.BuildFfmpegArgs(
                ticket,
                resolved,
                includeDub ? dubTicket : null,
                preferEng && includeDub,
                audioLang,
                "pipe:1",
                isPipe: true,
                useDubVideo: includeDub && syncDecision.UseDubVideo,
                includeAltAudio: includeDub && syncDecision.IncludeAltAudio),
            dubTicket is not null,
            Response.Body,
            label,
            logger,
            cancellationToken,
            onLiveStarted: () => _ = DirectMkvCacheHelper.StartOrJoinBackgroundRemux(cacheKey, BuildDiskArgs, logger)).ConfigureAwait(false);

        return new EmptyResult();
    }

    [HttpGet("misc")]
    [AllowAnonymous]
    public async Task<IActionResult> StreamMiscAsync(
        [FromQuery] string provider = "",
        [FromQuery] string id = "",
        [FromQuery] long exp = 0,
        [FromQuery] string sig = "",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(id) ||
            !MovieTvController.VerifySignature(Config, "misc", provider, id, exp, sig))
        {
            return StatusCode(StatusCodes.Status401Unauthorized, "Unauthorized: invalid or expired stream signature.");
        }

        if (!Config.EnableMiscModule)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Misc module is disabled.");
        }

        var match = miscProviders.FirstOrDefault(p =>
            string.Equals(p.ProviderId, provider.Trim(), StringComparison.OrdinalIgnoreCase) && p.IsEnabled(Config));
        if (match is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Requested Misc provider is disabled.");
        }

        var resolved = await match.ResolveStreamAsync(id.Trim(), Config.MiscAdFreeFiltering, cancellationToken).ConfigureAwait(false);
        if (resolved is null || string.IsNullOrWhiteSpace(resolved.Url))
        {
            return NotFound("No clean playable stream found.");
        }

        var video = new ResolvedVideo(
            Url: new Uri(resolved.Url),
            Quality: "best",
            Headers: resolved.Headers ?? new Dictionary<string, string>(),
            HardcodedEnglishSubtitles: false,
            Hls: resolved.IsHls);

        var playback = relay.Create(
            Guid.Empty,
            video,
            _ => Task.FromResult<IReadOnlyList<ResolvedVideo>>(new[] { video }),
            () => Config.EnableMiscModule && match.IsEnabled(Config));

        return Redirect(playback.Url);
    }
}
