using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// Exposes Newznab indexer and SABnzbd download-client emulation endpoints for Prowlarr, Sonarr, and Radarr.
/// </summary>
[ApiController]
[Route("StreamHub")]
[Route("AnimeKai")]
public class ArrBridgeController : ControllerBase
{
    private readonly NewznabIndexerService _newznab;
    private readonly AnimeDownloadEmulationService _downloadService;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArrBridgeController"/> class.
    /// </summary>
    public ArrBridgeController(NewznabIndexerService newznab, AnimeDownloadEmulationService downloadService)
    {
        _newznab = newznab;
        _downloadService = downloadService;
    }

    private static PluginConfiguration EnsureConfig()
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (string.IsNullOrWhiteSpace(cfg.ArrApiKey))
        {
            cfg.ArrApiKey = Guid.NewGuid().ToString("N");
            Plugin.Instance?.SaveConfiguration();
        }

        return cfg;
    }

    private bool IsAuthorized(string? apikey, PluginConfiguration cfg)
    {
        if (!cfg.EnableArrIndexer)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(cfg.ArrApiKey) &&
               string.Equals(apikey?.Trim(), cfg.ArrApiKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// Newznab-compatible endpoint (?t=caps|tvsearch|movie|search|get).
    /// </summary>
    [HttpGet("Newznab")]
    [AllowAnonymous]
    public async Task<IActionResult> Newznab(
        [FromQuery] string? t = "caps",
        [FromQuery] string? apikey = null,
        [FromQuery] string? q = null,
        [FromQuery] string? tvdbid = null,
        [FromQuery] string? imdbid = null,
        [FromQuery] string? tmdbid = null,
        [FromQuery] int? season = null,
        [FromQuery] int? ep = null,
        [FromQuery] string? id = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = EnsureConfig();
        if (!cfg.EnableArrIndexer)
        {
            return NotFound();
        }

        var mode = (t ?? "caps").ToLowerInvariant();
        if (mode == "caps")
        {
            return Content(_newznab.BuildCapsXml(), "application/xml", Encoding.UTF8);
        }

        if (!IsAuthorized(apikey, cfg))
        {
            return Unauthorized(new { error = "Invalid or missing AnimeKai ArrApiKey." });
        }

        if (mode == "get")
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return BadRequest();
            }

            var nzbXml = _newznab.BuildSyntheticNzb(id);
            return File(Encoding.UTF8.GetBytes(nzbXml), "application/x-nzb", "AnimeKai-Release.nzb");
        }

        var reqBase = $"{Request.Scheme}://{Request.Host}";
        var rssXml = await _newznab.SearchAsync(
            mode,
            q,
            tvdbid,
            imdbid,
            tmdbid,
            season,
            ep,
            reqBase,
            cfg.ArrApiKey,
            cfg,
            cancellationToken).ConfigureAwait(false);

        return Content(rssXml, "application/xml", Encoding.UTF8);
    }

    /// <summary>
    /// SABnzbd-compatible API endpoint for Sonarr v4 and Radarr v5.
    /// </summary>
    [HttpGet("Sabnzbd/api")]
    [HttpPost("Sabnzbd/api")]
    [AllowAnonymous]
    public async Task<IActionResult> SabnzbdApi(
        [FromQuery] string? mode = null,
        [FromQuery] string? apikey = null,
        [FromQuery] string? name = null,
        [FromQuery] string? cat = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = EnsureConfig();
        if (!cfg.EnableArrIndexer)
        {
            return NotFound();
        }

        var op = (mode ?? Request.Form["mode"].ToString()).ToLowerInvariant();
        if (op == "version")
        {
            return Ok(new { version = "4.2.0" });
        }

        var key = apikey ?? (Request.HasFormContentType ? Request.Form["apikey"].ToString() : null);
        if (!IsAuthorized(key, cfg))
        {
            return Unauthorized(new { status = false, error = "API Key Incorrect" });
        }

        switch (op)
        {
            case "get_config":
                return Ok(_downloadService.GetSabConfig(cfg));
            case "queue":
                return Ok(_downloadService.GetQueue());
            case "history":
                return Ok(_downloadService.GetHistory());
            case "addurl":
                {
                    var url = name ?? (Request.HasFormContentType ? Request.Form["name"].ToString() : null);
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        return BadRequest(new { status = false, error = "Missing URL" });
                    }

                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    var nzbXml = await http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
                    var nzoId = _downloadService.EnqueueNzb(nzbXml, cat, cfg);
                    return Ok(new { status = true, nzo_ids = new[] { nzoId } });
                }
            case "addfile":
                {
                    if (!Request.HasFormContentType || Request.Form.Files.Count == 0)
                    {
                        return BadRequest(new { status = false, error = "Missing NZB file" });
                    }

                    using var reader = new StreamReader(Request.Form.Files[0].OpenReadStream(), Encoding.UTF8);
                    var nzbXml = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                    var formCat = cat ?? Request.Form["cat"].ToString();
                    var nzoId = _downloadService.EnqueueNzb(nzbXml, formCat, cfg);
                    return Ok(new { status = true, nzo_ids = new[] { nzoId } });
                }
            default:
                return Ok(new { status = true });
        }
    }
}
