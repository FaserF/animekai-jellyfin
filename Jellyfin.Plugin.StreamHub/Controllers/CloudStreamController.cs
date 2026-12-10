using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Providers.CloudStream;
using Jellyfin.Plugin.StreamHub.Services;
using Jellyfin.Plugin.StreamHub.Virtual;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// Universal CloudStream gateway, on-demand HTTPS MKV download, and tracker sync endpoints.
/// </summary>
[ApiController]
[Route("StreamHub/CloudStream")]
[Route("AnimeKai/CloudStream")]
[Authorize]
public class CloudStreamController : ControllerBase
{
    private readonly CloudStreamGatewayClient _gateway;
    private readonly TrackerSyncService _tracker;
    private readonly AnimeVirtualStore? _virtualStore;
    private readonly ILogger<CloudStreamController> _logger;

    public CloudStreamController(
        CloudStreamGatewayClient gateway,
        TrackerSyncService tracker,
        ILogger<CloudStreamController> logger,
        AnimeVirtualStore? virtualStore = null)
    {
        _gateway = gateway;
        _tracker = tracker;
        _logger = logger;
        _virtualStore = virtualStore;
    }

    [HttpGet("Search")]
    public async Task<IActionResult> Search([FromQuery] string q, [FromQuery] string type = "all", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q)) return BadRequest(new { error = "Missing query q" });
        var results = await _gateway.SearchAsync(q, type, ct).ConfigureAwait(false);
        return Ok(new { query = q, results });
    }

    [HttpPost("Download")]
    public async Task<IActionResult> Download([FromBody] OnDemandDownloadRequest request, CancellationToken ct = default)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.EnableOnDemandDownload)
        {
            return StatusCode(403, new { error = "On-demand download is disabled in plugin configuration." });
        }

        if (string.IsNullOrWhiteSpace(request.Provider) || string.IsNullOrWhiteSpace(request.EpisodeId) || string.IsNullOrWhiteSpace(request.Title))
        {
            return BadRequest(new { error = "Provider, EpisodeId, and Title are required." });
        }

        var watch = await _gateway.WatchEpisodeAsync(request.Provider, request.EpisodeId, request.MediaId, ct).ConfigureAwait(false);
        var source = watch?.Sources.FirstOrDefault();
        if (source == null || !Uri.TryCreate(source.Url, UriKind.Absolute, out var srcUri) || srcUri.Scheme != Uri.UriSchemeHttps)
        {
            return NotFound(new { error = "No valid HTTPS stream source found." });
        }

        var baseDir = !string.IsNullOrWhiteSpace(cfg.OnDemandDownloadPath)
            ? cfg.OnDemandDownloadPath
            : Path.Combine(Path.GetTempPath(), "animekai-downloads");
        Directory.CreateDirectory(baseDir);

        var safeName = string.Concat(request.Title.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "download";
        var outputPath = Path.Combine(baseDir, $"{safeName}.mkv");

        var args = $"-y -i \"{srcUri}\" -c copy -f matroska \"{outputPath}\"";
        using var proc = Process.Start(new ProcessStartInfo("ffmpeg", args)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        if (proc == null) return StatusCode(500, new { error = "Failed to start ffmpeg" });
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            var err = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            _logger.LogWarning("ffmpeg download failed ({Code}): {Err}", proc.ExitCode, err);
            return StatusCode(502, new { error = "ffmpeg remux failed", exitCode = proc.ExitCode });
        }

        return Ok(new { status = "downloaded", path = outputPath });
    }

    [HttpPost("Tracker/Scrobble")]
    public async Task<IActionResult> Scrobble([FromQuery] string title, [FromQuery] int episode = 1, CancellationToken ct = default)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.EnableTrackerSync)
        {
            return StatusCode(403, new { error = "Tracker sync is disabled in plugin configuration." });
        }
        await _tracker.ScrobbleEpisodeAsync(cfg, title, episode, ct).ConfigureAwait(false);
        return Ok(new { status = "scrobbled", title, episode });
    }

    [HttpGet("Sections/{sectionId}")]
    public async Task<IActionResult> GetHomeSectionItems([FromRoute] string sectionId, CancellationToken ct = default)
    {
        if (_virtualStore == null)
        {
            return Ok(new QueryResult<BaseItemDto>(Array.Empty<BaseItemDto>()));
        }

        var (type, category) = sectionId switch
        {
            "anime-airing" => ("anime", "airing"),
            "anime-popular" => ("anime", "popular"),
            "movies-trending" => ("movie", "trending"),
            _ => ("anime", "trending")
        };

        var feed = await _gateway.GetFeedsAsync(type, category, 1, ct).ConfigureAwait(false);
        var dtos = feed.Take(20).Select(item => AnimeVirtualStore.ToBaseItemDto(_storeRegister(item))).ToArray();
        return Ok(new QueryResult<BaseItemDto>(dtos));
    }

    private AnimeVirtualEntry _storeRegister(CloudStreamMediaItem item) => _virtualStore!.RegisterMediaItem(item);
}

public class OnDemandDownloadRequest
{
    public string Provider { get; set; } = string.Empty;
    public string EpisodeId { get; set; } = string.Empty;
    public string? MediaId { get; set; }
    public string Title { get; set; } = string.Empty;
}
