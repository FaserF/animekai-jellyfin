using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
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
    ILogger<DirectStreamController> logger) : ControllerBase
{
    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    [HttpGet("anime")]
    [AllowAnonymous]
    public async Task StreamAnimeAsync(
        [FromQuery] int aniListId,
        [FromQuery] decimal ep = 1,
        [FromQuery] long exp = 0,
        [FromQuery] string sig = "",
        CancellationToken cancellationToken = default)
    {
        var epStr = ep.ToString(CultureInfo.InvariantCulture);
        if (aniListId <= 0 || !MovieTvController.VerifySignature(Config, "direct-anime", epStr, aniListId.ToString(CultureInfo.InvariantCulture), exp, sig))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            await Response.WriteAsync("Unauthorized: invalid or expired stream signature.", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!Config.Streaming.EnableStreamingChannels || !SourceRegistry.AnyEnabled)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsync("Direct Anime sources are disabled.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var anime = await aniList.GetAsync(aniListId, cancellationToken).ConfigureAwait(false);
        var siteMatches = await animeSources.SearchAsync(anime, cancellationToken).ConfigureAwait(false);
        ResolvedVideo? resolved = null;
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
                resolved = playback.Videos.FirstOrDefault();
                if (resolved is not null)
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Direct anime resolution failed on {Site} for {AniListId} ep {Ep}", match.Id, aniListId, ep);
            }
        }

        if (resolved is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            await Response.WriteAsync("No playable stream found across enabled direct anime sources.", cancellationToken).ConfigureAwait(false);
            return;
        }

        await PipeVideoViaFfmpegAsync(resolved, cancellationToken).ConfigureAwait(false);
    }

    [HttpGet("film")]
    [AllowAnonymous]
    public async Task StreamFilmAsync(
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
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            await Response.WriteAsync("Unauthorized: invalid or expired stream signature.", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!Config.Streaming.EnableStreamingChannels || !FilmChannel.IsAvailable)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsync("Direct Movies/TV channel is disabled or TMDB key is missing.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var film = await tmdb.GetAsync(filmKind, tmdbId, cancellationToken).ConfigureAwait(false);
        var versions = await filmSources.ResolveAllAsync(
            film,
            filmKind == FilmKind.Tv ? season : null,
            filmKind == FilmKind.Tv ? ep : null,
            cancellationToken).ConfigureAwait(false);

        var ranked = FilmSources.Rank(versions, FilmSources.MaxHeight, FilmSources.PreferH264);
        var resolved = ranked.SelectMany(v => v.Videos).FirstOrDefault();
        if (resolved is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            await Response.WriteAsync("No playable stream found across enabled direct film sources.", cancellationToken).ConfigureAwait(false);
            return;
        }

        await PipeVideoViaFfmpegAsync(resolved, cancellationToken).ConfigureAwait(false);
    }

    internal static string SignPayload(PluginConfiguration config, string provider, string episodeId, string mediaId, long exp)
    {
        var payload = $"{provider}:{episodeId}:{mediaId}:{exp}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config.StreamSigningSecret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private async Task PipeVideoViaFfmpegAsync(ResolvedVideo resolved, CancellationToken cancellationToken)
    {
        var ffmpegPath = System.IO.File.Exists("/usr/lib/jellyfin-ffmpeg/ffmpeg") ? "/usr/lib/jellyfin-ffmpeg/ffmpeg" : "ffmpeg";
        var args = new List<string>
        {
            "-nostdin", "-hide_banner", "-loglevel", "warning",
            "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5"
        };

        if (resolved.Headers.Count > 0)
        {
            var headerBlock = string.Join("\r\n", resolved.Headers.Select(kv => $"{kv.Key}: {kv.Value}")) + "\r\n";
            args.AddRange(["-headers", headerBlock]);
        }

        args.AddRange(["-i", resolved.Url.ToString()]);
        var subs = (resolved.Subtitles ?? []).Where(s => s.Url is not null).Take(8).ToList();
        foreach (var sub in subs)
        {
            args.AddRange(["-i", sub.Url.ToString()]);
        }

        args.AddRange(["-map", "0:v:0?", "-map", "0:a?"]);
        for (var i = 0; i < subs.Count; i++)
        {
            args.AddRange(["-map", $"{i + 1}:s:0?", $"-metadata:s:s:{i}", $"title={subs[i].Label}", $"-metadata:s:s:{i}", $"language={subs[i].Language}"]);
        }

        args.AddRange(["-c:v", "copy", "-c:a", "copy", "-c:s", "srt", "-f", "matroska", "pipe:1"]);

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "video/x-matroska";

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var a in args)
        {
            proc.StartInfo.ArgumentList.Add(a);
        }

        proc.Start();
        try
        {
            await proc.StandardOutput.BaseStream.CopyToAsync(Response.Body, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}
