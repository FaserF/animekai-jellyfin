using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Movies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// Authenticated and HMAC-signed streaming controller for non-anime Movies and TV Shows.
/// </summary>
[ApiController]
[Route("MovieTv")]
public class MovieTvController : ControllerBase
{
    private readonly MovieTvConsumetClient _client;
    private readonly ILogger<MovieTvController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MovieTvController"/> class.
    /// </summary>
    public MovieTvController(MovieTvConsumetClient client, ILogger<MovieTvController> logger)
    {
        _client = client;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Streams a Movie or TV episode as a remuxed Matroska stream with multi-subtitles, verified via HMAC-SHA256.
    /// </summary>
    [HttpGet("Stream")]
    [AllowAnonymous]
    public async Task StreamAsync(
        [FromQuery] string provider,
        [FromQuery] string episodeId,
        [FromQuery] string mediaId = "",
        [FromQuery] long exp = 0,
        [FromQuery] string sig = "",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(episodeId))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsync("Missing provider or episodeId.", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!VerifySignature(Config, provider, episodeId, mediaId, exp, sig))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            await Response.WriteAsync("Unauthorized: invalid or expired stream signature.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var watch = await _client.GetWatchAsync(Config, episodeId, mediaId, provider, cancellationToken).ConfigureAwait(false);
        var source = watch?.Sources.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Url));
        if (source == null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            await Response.WriteAsync("No HTTPS stream sources available.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var ffmpegPath = ResolveFfmpegPath();
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning",
            "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5",
            "-i", source.Url
        };

        var subs = (watch?.Subtitles ?? new List<MovieSubtitleTrack>()).Where(s => !string.IsNullOrWhiteSpace(s.Url)).Take(8).ToList();
        foreach (var sub in subs)
        {
            args.AddRange(new[] { "-i", sub.Url });
        }

        args.AddRange(new[] { "-map", "0:v:0?", "-map", "0:a?" });
        for (var i = 0; i < subs.Count; i++)
        {
            args.AddRange(new[] { "-map", $"{i + 1}:s:0?", $"-metadata:s:s:{i}", $"title={subs[i].Lang}" });
        }

        args.AddRange(new[] { "-c:v", "copy", "-c:a", "copy", "-c:s", "srt", "-f", "matroska", "pipe:1" });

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
            // Client disconnected or seeked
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
                    // Already exited
                }
            }
        }
    }

    internal static string CreateSignature(PluginConfiguration config, string provider, string episodeId, string mediaId, long exp)
    {
        if (string.IsNullOrWhiteSpace(config.StreamSigningSecret))
        {
            return string.Empty;
        }

        var payload = $"{provider}:{episodeId}:{mediaId}:{exp}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config.StreamSigningSecret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    internal static bool VerifySignature(PluginConfiguration config, string provider, string episodeId, string mediaId, long exp, string sig)
    {
        if (string.IsNullOrWhiteSpace(config.StreamSigningSecret))
        {
            return true;
        }

        if (exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || string.IsNullOrWhiteSpace(sig))
        {
            return false;
        }

        var payload = $"{provider}:{episodeId}:{mediaId}:{exp}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config.StreamSigningSecret));
        var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(sig.ToLowerInvariant()),
            Encoding.UTF8.GetBytes(expected));
    }

    private static string ResolveFfmpegPath()
    {
        if (System.IO.File.Exists("/usr/lib/jellyfin-ffmpeg/ffmpeg"))
        {
            return "/usr/lib/jellyfin-ffmpeg/ffmpeg";
        }

        return "ffmpeg";
    }
}
