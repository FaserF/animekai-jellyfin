using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Models;
using Jellyfin.Plugin.StreamHub.Services;
using Jellyfin.Plugin.StreamHub.Services.Recommendations;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// REST API controller for personalized on-demand AI recommendations, dismissals, and 1-click requests.
/// </summary>
[ApiController]
[Route("StreamHub/Recommendations")]
[Route("AnimeKai/Recommendations")]
[Authorize(Policy = Policies.RequiresElevation)]
public class RecommendationsController : ControllerBase
{
    private readonly AiRecommendationService _recommendationService;
    private readonly UserTasteProfileService _tasteService;
    private readonly RecommendationDismissalStore _dismissalStore;
    private readonly StreamRequestService _requestService;
    private readonly SeerrBridgeService _seerrBridge;
    private readonly IUserManager _userManager;
    private readonly ILogger<RecommendationsController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecommendationsController"/> class.
    /// </summary>
    public RecommendationsController(
        AiRecommendationService recommendationService,
        UserTasteProfileService tasteService,
        RecommendationDismissalStore dismissalStore,
        StreamRequestService requestService,
        SeerrBridgeService seerrBridge,
        IUserManager userManager,
        ILogger<RecommendationsController> logger)
    {
        _recommendationService = recommendationService;
        _tasteService = tasteService;
        _dismissalStore = dismissalStore;
        _requestService = requestService;
        _seerrBridge = seerrBridge;
        _userManager = userManager;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Lists all Jellyfin users and their eligible libraries for recommendation filtering.
    /// </summary>
    [HttpGet("Users")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<List<RecommendationUserInfo>> GetUsers()
    {
        return Ok(_tasteService.GetUsersWithLibraries(Config));
    }

    /// <summary>
    /// Generates personalized AI or Seerr recommendations on demand via GET query parameters.
    /// </summary>
    [HttpGet("Generate")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<RecommendationResponse>> GenerateGet(
        [FromQuery] Guid userId,
        [FromQuery] string? mediaType = null,
        [FromQuery] int count = 8,
        [FromQuery] int? movieCount = null,
        [FromQuery] int? seriesCount = null,
        [FromQuery] string? source = null,
        [FromQuery] double? minRating = null,
        [FromQuery] int? minVoteCount = null,
        [FromQuery] int? minYear = null,
        [FromQuery] int? maxYear = null,
        [FromQuery] int minEpisodes = 24,
        [FromQuery] string? audioPreference = null,
        [FromQuery] string? moodPrompt = null,
        [FromQuery] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var req = new RecommendationRequest
        {
            UserId = userId,
            MediaType = mediaType ?? string.Empty,
            Count = count,
            MovieCount = movieCount,
            SeriesCount = seriesCount,
            Source = source,
            MinRating = minRating,
            MinVoteCount = minVoteCount,
            MinYear = minYear,
            MaxYear = maxYear,
            MinEpisodes = minEpisodes,
            AudioPreference = audioPreference ?? string.Empty,
            MoodPrompt = moodPrompt,
            DryRun = dryRun
        };

        return Generate(req, cancellationToken);
    }

    /// <summary>
    /// Generates personalized AI recommendations on demand for the specified user and filters.
    /// </summary>
    [HttpPost("Generate")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RecommendationResponse>> Generate(
        [FromBody] RecommendationRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null || request.UserId == Guid.Empty)
        {
            return BadRequest(new { error = "UserId is required." });
        }

        try
        {
            var result = await _recommendationService.GenerateAsync(request, Config, cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "AI recommendation generation failed for user {UserId}", request.UserId);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Submits a 1-click request for a recommended title via Seerr and/or StreamRequestService.
    /// </summary>
    [HttpPost("Request")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<object>> RequestTitle(
        [FromBody] SubmitRecommendationRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Title))
        {
            return BadRequest(new { error = "Title is required." });
        }

        var username = request.UserId != Guid.Empty
            ? _userManager.GetUserById(request.UserId)?.Username ?? "Admin"
            : "Admin";

        var mode = (request.DeliveryMode ?? Config.AutoRecommendDeliveryMode ?? "auto").Trim().ToLowerInvariant();
        if (mode == "seerr" && request.TmdbId.HasValue && request.TmdbId.Value > 0)
        {
            var ok = await _seerrBridge.RequestMediaAsync(request.Title.Trim(), request.TmdbId.Value, request.MediaType, Config, cancellationToken).ConfigureAwait(false);
            return Ok(new { title = request.Title.Trim(), deliveryMode = "seerr", requested = ok, status = ok ? "Requested in Seerr" : "Seerr request failed" });
        }

        var record = await _requestService.SubmitRequestAsync(
            request.Title.Trim(),
            request.Slug,
            request.TmdbId,
            username,
            cancellationToken).ConfigureAwait(false);

        if (mode == "both" && request.TmdbId.HasValue && request.TmdbId.Value > 0)
        {
            await _seerrBridge.RequestMediaAsync(request.Title.Trim(), request.TmdbId.Value, request.MediaType, Config, cancellationToken).ConfigureAwait(false);
        }

        return Ok(record);
    }

    /// <summary>
    /// Triggers the SuggestArr-parity auto-recommendation run on demand.
    /// </summary>
    [HttpPost("RunAuto")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> RunAuto(CancellationToken cancellationToken)
    {
        var count = await _recommendationService.RunAutoProvisionAsync(Config, cancellationToken).ConfigureAwait(false);
        return Ok(new { provisioned = count, dryRun = Config.AutoRecommendDryRun });
    }

    /// <summary>
    /// Lists all dismissed / already-seen titles for a user.
    /// </summary>
    [HttpGet("Dismissals")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<IReadOnlyList<DismissedTitleEntry>> GetDismissals([FromQuery] Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return BadRequest(new { error = "userId is required." });
        }

        return Ok(_dismissalStore.GetDismissed(userId));
    }

    /// <summary>
    /// Marks a title as already seen or not interested so it is excluded from future recommendations.
    /// </summary>
    [HttpPost("Dismiss")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<DismissedTitleEntry> Dismiss([FromBody] DismissRecommendationRequest request)
    {
        if (request == null || request.UserId == Guid.Empty || string.IsNullOrWhiteSpace(request.Title))
        {
            return BadRequest(new { error = "UserId and Title are required." });
        }

        var entry = _dismissalStore.AddDismissal(request.UserId, request.Title, request.Reason);
        return Ok(entry);
    }

    /// <summary>
    /// Removes a previously dismissed title for a user.
    /// </summary>
    [HttpDelete("Dismiss")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult RemoveDismissal([FromQuery] Guid userId, [FromQuery] string title)
    {
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(title))
        {
            return BadRequest(new { error = "userId and title are required." });
        }

        var removed = _dismissalStore.RemoveDismissal(userId, title);
        return Ok(new { removed });
    }
}
