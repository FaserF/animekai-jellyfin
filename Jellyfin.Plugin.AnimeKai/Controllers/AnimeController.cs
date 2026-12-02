using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Api;
using Jellyfin.Plugin.AnimeKai.Configuration;
using Jellyfin.Plugin.AnimeKai.Providers;
using Jellyfin.Plugin.AnimeKai.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Controllers;

/// <summary>
/// REST API controller for Anime Kai &amp; Fan-Edits plugin management.
/// Supports both /AnimeKai/* and /Rezero/* routes for 100% backward compatibility.
/// </summary>
[ApiController]
[Route("AnimeKai")]
[Route("Rezero")]
public class AnimeController : ControllerBase
{
    private readonly IAnimeSyncService _syncService;
    private readonly IEnumerable<IAnimeStreamProvider> _providers;
    private readonly IRezeroApiClient _rezeroApiClient;
    private readonly SeerrBridgeService _seerrBridge;
    private readonly AnimeRequestService _requestService;
    private readonly MediaBrowser.Controller.Library.ILibraryManager _libraryManager;
    private readonly ILogger<AnimeController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeController"/> class.
    /// </summary>
    public AnimeController(
        IAnimeSyncService syncService,
        IEnumerable<IAnimeStreamProvider> providers,
        IRezeroApiClient rezeroApiClient,
        SeerrBridgeService seerrBridge,
        AnimeRequestService requestService,
        MediaBrowser.Controller.Library.ILibraryManager libraryManager,
        ILogger<AnimeController> logger)
    {
        _syncService = syncService;
        _providers = providers;
        _rezeroApiClient = rezeroApiClient;
        _seerrBridge = seerrBridge;
        _requestService = requestService;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Retrieves current synchronization status, active providers, and storage detection info.
    /// </summary>
    [HttpGet("Status")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetStatus()
    {
        var storageRoot = _syncService.ResolveDedicatedStorageRoot();
        var targetLibraryRoot = AnimeStorageLinker.ResolveTargetTvLibraryRoot(Config, _libraryManager) ?? storageRoot;
        var isSymlinkActive = false;
        try
        {
            var probeTargets = new[]
            {
                Path.Combine(targetLibraryRoot, "One Pace", "Season 01"),
                Path.Combine(targetLibraryRoot, "Naruto Kai", "Season 01"),
                Path.Combine(targetLibraryRoot, "Bleach Kai", "Season 01"),
                Path.Combine(storageRoot, "ReZero", Config.SeasonFolder)
            };

            if (Directory.Exists(targetLibraryRoot))
            {
                foreach (var rzDir in Directory.GetDirectories(targetLibraryRoot, "*Re*ZERO*", SearchOption.TopDirectoryOnly))
                {
                    var rzSeason = Path.Combine(rzDir, Config.SeasonFolder);
                    if (Directory.Exists(rzSeason) && !string.IsNullOrEmpty(new DirectoryInfo(rzSeason).LinkTarget))
                    {
                        isSymlinkActive = true;
                        break;
                    }
                }
            }

            if (!isSymlinkActive)
            {
                isSymlinkActive = probeTargets.Any(p => Directory.Exists(p) && !string.IsNullOrEmpty(new DirectoryInfo(p).LinkTarget));
            }
        }
        catch
        {
            isSymlinkActive = false;
        }

        var providerStatuses = _providers.Select(p => new
        {
            p.ProviderId,
            p.DisplayName,
            Enabled = p.IsEnabled(Config)
        }).ToList();

        return Ok(new
        {
            StorageRoot = storageRoot,
            DedicatedStoragePath = Config.DedicatedStoragePath,
            AutoRegisterLibraryPath = Config.AutoRegisterLibraryPath,
            DefaultTargetLibraryPath = Config.DefaultTargetLibraryPath,
            ResolvedTargetLibraryPath = targetLibraryRoot,
            EnableSymlink = Config.EnableSymlink,
            IsSymlinkActive = isSymlinkActive,
            EnableAutoSync = Config.EnableAutoSync,
            SyncIntervalHours = Config.SyncIntervalHours,
            LastSyncUtc = Config.LastSyncUtc,
            LastSyncStatus = Config.LastSyncStatus,
            TotalSyncedEpisodes = Config.TotalSyncedEpisodes,
            CleanOppositeModeFiles = Config.CleanOppositeModeFiles,
            OfferAllQualitiesInPlayer = Config.OfferAllQualitiesInPlayer,
            Providers = providerStatuses,

            // Re:Zero fields for backwards compatibility
            EnableRezero = Config.EnableRezero,
            IntegrationMode = Config.IntegrationMode,
            MatchingStrategy = Config.MatchingStrategy,
            TargetSeriesPath = Config.TargetSeriesPath,
            SeasonFolder = Config.SeasonFolder,
            SeasonNumber = Config.SeasonNumber,
            SyncMode = Config.SyncMode,
            PreferredLanguage = Config.PreferredLanguage,
            PreferredCaptions = Config.PreferredCaptions,
            StreamFormat = Config.StreamFormat,

            // One Pace
            EnableOnePace = Config.EnableOnePace,
            OnePaceIntegrationMode = Config.OnePaceIntegrationMode,
            OnePaceLanguage = Config.OnePaceLanguage,
            OnePacePreferredQuality = Config.OnePacePreferredQuality,

            // Naruto Kai & Bleach Kai
            EnableNarutoKai = Config.EnableNarutoKai,
            EnableBleachKai = Config.EnableBleachKai,

            // Consumet
            EnableConsumet = Config.EnableConsumet,
            ConsumetApiUrl = Config.ConsumetApiUrl,
            ConsumetProvider = Config.ConsumetProvider,
            ConsumetSubscribedShows = Config.ConsumetSubscribedShows
        });
    }

    /// <summary>
    /// Fetches all registered providers and their active states.
    /// </summary>
    [HttpGet("Providers")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetProviders()
    {
        return Ok(_providers.Select(p => new
        {
            p.ProviderId,
            p.DisplayName,
            Enabled = p.IsEnabled(Config)
        }));
    }

    /// <summary>
    /// Discovers or searches anime via Seerr (anime-filtered) or Jikan fallback.
    /// </summary>
    [HttpGet("Discover")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<AnimeDiscoverItem>>> DiscoverAnime(
        [FromQuery] string? query = null,
        CancellationToken cancellationToken = default)
    {
        var items = await _seerrBridge.DiscoverAnimeAsync(query, Config, cancellationToken).ConfigureAwait(false);
        return Ok(items);
    }

    /// <summary>
    /// Lists recent anime requests submitted through the portal.
    /// </summary>
    [HttpGet("Requests")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<AnimeRequestRecord>> GetRequests()
    {
        return Ok(_requestService.GetRequests());
    }

    /// <summary>
    /// Submits an anime request, auto-fulfills via enabled providers/Consumet, and notifies via Seerr.
    /// </summary>
    [HttpPost("Request")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AnimeRequestRecord>> SubmitRequest(
        [FromBody] AnimeRequestDto body,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(body?.Title))
        {
            return BadRequest(new { error = "Title is required." });
        }

        var username = User?.Identity?.Name ?? "Jellyfin User";
        var record = await _requestService.SubmitRequestAsync(body.Title, body.Slug, body.TmdbId, username, cancellationToken).ConfigureAwait(false);
        return Ok(record);
    }

    /// <summary>
    /// Remuxes Re:Zero v2/master.m3u8 on-the-fly into a Matroska (.mkv) stream with all JP/EN audio and subtitle tracks,
    /// ensuring 100% compatibility with Android TV ExoPlayer and browsers (zero video transcoding).
    /// </summary>
    [HttpGet("Stream/rezero/{arc}/{ep}.mkv")]
    [AllowAnonymous]
    public async Task StreamRezeroMkv(string arc, string ep, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(arc) || string.IsNullOrWhiteSpace(ep) ||
            arc.Contains("..", StringComparison.Ordinal) || ep.Contains("..", StringComparison.Ordinal))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var baseUrl = $"https://media.rezeroperfect.run/HLS/{Uri.EscapeDataString(arc)}/{Uri.EscapeDataString(ep)}/v2";
        var ffmpegPath = System.IO.File.Exists("/usr/lib/jellyfin-ffmpeg/ffmpeg") ? "/usr/lib/jellyfin-ffmpeg/ffmpeg" : "ffmpeg";

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-fflags");
        psi.ArgumentList.Add("+genpts");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add($"{baseUrl}/video/1080p/index.m3u8");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add($"{baseUrl}/audio/jp/index.m3u8");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add($"{baseUrl}/audio/en/index.m3u8");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add($"{baseUrl}/subs/jp/jp.vtt?v=v2");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add($"{baseUrl}/subs/en/en.vtt?v=v2");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("1:a:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("2:a:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("3:s:0?");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("4:s:0?");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-c:s");
        psi.ArgumentList.Add("srt");
        psi.ArgumentList.Add("-metadata:s:a:0");
        psi.ArgumentList.Add("language=jpn");
        psi.ArgumentList.Add("-metadata:s:a:0");
        psi.ArgumentList.Add("title=Japanese");
        psi.ArgumentList.Add("-disposition:a:0");
        psi.ArgumentList.Add("default");
        psi.ArgumentList.Add("-metadata:s:a:1");
        psi.ArgumentList.Add("language=eng");
        psi.ArgumentList.Add("-metadata:s:a:1");
        psi.ArgumentList.Add("title=English");
        psi.ArgumentList.Add("-disposition:a:1");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-metadata:s:s:0");
        psi.ArgumentList.Add("language=eng");
        psi.ArgumentList.Add("-metadata:s:s:0");
        psi.ArgumentList.Add("title=English (Japanese Audio)");
        psi.ArgumentList.Add("-disposition:s:0");
        psi.ArgumentList.Add("default");
        psi.ArgumentList.Add("-metadata:s:s:1");
        psi.ArgumentList.Add("language=eng");
        psi.ArgumentList.Add("-metadata:s:s:1");
        psi.ArgumentList.Add("title=English Dub");
        psi.ArgumentList.Add("-disposition:s:1");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-max_interleave_delta");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("matroska");
        psi.ArgumentList.Add("pipe:1");

        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc == null)
        {
            Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "video/x-matroska";
        Response.Headers["Access-Control-Allow-Origin"] = "*";

        using var reg = cancellationToken.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not kill ffmpeg remux process on client disconnect");
            }
        });

        try
        {
            await proc.StandardOutput.BaseStream.CopyToAsync(Response.Body, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected
        }
    }

    /// <summary>
    /// Proxies Re:Zero HLS playlists and segments through Jellyfin so clients never hit CORS-blocked direct origins.
    /// </summary>
    [HttpGet("HlsProxy/{**path}")]
    [AllowAnonymous]
    public async Task<IActionResult> ProxyRezeroHls(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("..", StringComparison.Ordinal))
        {
            return BadRequest();
        }

        var upstreamUrl = $"https://media.rezeroperfect.run/{path.TrimStart('/')}{Request.QueryString}";
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var resp = await http.GetAsync(upstreamUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return StatusCode((int)resp.StatusCode);
        }

        Response.Headers["Access-Control-Allow-Origin"] = "*";
        var contentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return File(bytes, contentType);
    }

    /// <summary>
    /// Request body for POST /AnimeKai/Request.
    /// </summary>
    public sealed class AnimeRequestDto
    {
        /// <summary>Gets or sets the anime title.</summary>
        public string Title { get; set; } = string.Empty;
        /// <summary>Gets or sets the optional slug.</summary>
        public string? Slug { get; set; }
        /// <summary>Gets or sets the optional TMDB ID for Seerr notifications.</summary>
        public int? TmdbId { get; set; }
    }

    /// <summary>
    /// Fetches latest release updates and changelog.
    /// </summary>
    [HttpGet("Updates")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> GetUpdates(CancellationToken cancellationToken)
    {
        var updates = await _rezeroApiClient.GetUpdatesAsync(cancellationToken).ConfigureAwait(false);
        return Ok(updates?.Updates ?? new());
    }

    /// <summary>
    /// Triggers an immediate synchronization run across all enabled providers, or a specific provider.
    /// </summary>
    [HttpPost("Sync")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<object>> TriggerSync([FromQuery] string? provider = null, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Manual sync triggered via REST API (Filter: {Provider})...", provider ?? "All");
        try
        {
            var result = await _syncService.SyncAllAsync(provider, cancellationToken).ConfigureAwait(false);
            return Ok(new
            {
                Success = result.Success,
                Message = result.Message,
                Count = result.TotalEpisodesSynced,
                Providers = result.ProviderResults
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Manual sync triggered via REST API failed.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                Success = false,
                Message = $"Sync failed: {ex.Message}",
                Error = ex.ToString()
            });
        }
    }
}
