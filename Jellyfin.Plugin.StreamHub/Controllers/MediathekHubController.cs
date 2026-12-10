using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Integration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Subscriptions;
using MediaBrowser.Common.Api;
using MediathekView.Api.External;
using MediathekView.Api.Models;
using MediathekView.Api.Models.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// Unified StreamHub REST endpoints for Mediathek smart requesting, Top Streams, and Recommendations.
/// </summary>
[ApiController]
[Route("StreamHub/Mediathek")]
public class MediathekHubController : ControllerBase
{
    private readonly IMediathekViewApiClient _apiClient;
    private readonly IConfigurationProvider _configProvider;
    private readonly ISubscriptionProcessor _subscriptionProcessor;
    private readonly ISeerrNotificationService _seerrNotification;
    private readonly ILogger<MediathekHubController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediathekHubController"/> class.
    /// </summary>
    public MediathekHubController(
        IMediathekViewApiClient apiClient,
        IConfigurationProvider configProvider,
        ISubscriptionProcessor subscriptionProcessor,
        ISeerrNotificationService seerrNotification,
        ILogger<MediathekHubController> logger)
    {
        _apiClient = apiClient;
        _configProvider = configProvider;
        _subscriptionProcessor = subscriptionProcessor;
        _seerrNotification = seerrNotification;
        _logger = logger;
    }

    /// <summary>
    /// Returns Top Streams from MediathekViewWeb for configured channels.
    /// </summary>
    [HttpGet("TopStreams")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> GetTopStreams(CancellationToken cancellationToken)
    {
        var mediathek = _configProvider.Configuration;
        var items = await FetchTopStreamsAsync(mediathek, cancellationToken).ConfigureAwait(false);
        return Ok(items);
    }

    /// <summary>
    /// HomeScreenSections endpoint for Mediathek Top Streams.
    /// </summary>
    [HttpGet("Sections/top-streams")]
    [AllowAnonymous]
    public async Task<ActionResult> GetTopStreamsSection(CancellationToken cancellationToken)
    {
        var mediathek = _configProvider.Configuration;
        if (!mediathek.EnableMediathek || !mediathek.EnableMediathekHomeSections)
        {
            return Ok(new { Items = Array.Empty<object>(), TotalRecordCount = 0 });
        }

        var items = await FetchTopStreamsAsync(mediathek, cancellationToken).ConfigureAwait(false);
        return Ok(new { Items = items, TotalRecordCount = items.Count });
    }

    /// <summary>
    /// Returns recommended Mediathek shows/documentaries based on configured topics/channels.
    /// </summary>
    [HttpGet("Recommendations")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> GetRecommendations(CancellationToken cancellationToken)
    {
        var mediathek = _configProvider.Configuration;
        var items = await FetchRecommendedAsync(mediathek, cancellationToken).ConfigureAwait(false);
        return Ok(items);
    }

    /// <summary>
    /// HomeScreenSections endpoint for Mediathek Recommended.
    /// </summary>
    [HttpGet("Sections/recommended")]
    [AllowAnonymous]
    public async Task<ActionResult> GetRecommendedSection(CancellationToken cancellationToken)
    {
        var mediathek = _configProvider.Configuration;
        if (!mediathek.EnableMediathek || !mediathek.EnableMediathekHomeSections || !mediathek.EnableMediathekRecommendations)
        {
            return Ok(new { Items = Array.Empty<object>(), TotalRecordCount = 0 });
        }

        var items = await FetchRecommendedAsync(mediathek, cancellationToken).ConfigureAwait(false);
        return Ok(new { Items = items, TotalRecordCount = items.Count });
    }

    /// <summary>
    /// Smart-requests a Mediathek show/topic by adding it as a managed subscription and queuing provisioning in the background.
    /// </summary>
    [HttpPost("Request")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult SubmitSmartRequest([FromBody] MediathekSmartRequestDto request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Query))
        {
            return BadRequest(new { Message = "Query is required." });
        }

        var mediathek = _configProvider.Configuration;
        mediathek.EnableMediathek = true;

        var existing = mediathek.Subscriptions.FirstOrDefault(s =>
            string.Equals(s.Name, request.Name ?? request.Query, StringComparison.OrdinalIgnoreCase));

        if (existing == null)
        {
            bool useStrm = request.UseStrm ?? string.Equals(mediathek.MediathekSyncMode, "Stream", StringComparison.OrdinalIgnoreCase);
            var criteria = new System.Collections.ObjectModel.Collection<QueryFieldsDto>
            {
                new()
                {
                    Fields = new System.Collections.ObjectModel.Collection<QueryFieldType> { QueryFieldType.Topic, QueryFieldType.Title },
                    Query = request.Query.Trim()
                }
            };
            if (!string.IsNullOrWhiteSpace(request.Channel))
            {
                criteria.Add(new QueryFieldsDto
                {
                    Fields = new System.Collections.ObjectModel.Collection<QueryFieldType> { QueryFieldType.Channel },
                    Query = request.Channel.Trim()
                });
            }

            existing = new Subscription
            {
                Id = Guid.NewGuid(),
                Name = string.IsNullOrWhiteSpace(request.Name) ? request.Query.Trim() : request.Name.Trim(),
                IsEnabled = true,
                Search = new Providers.Mediathek.Configuration.SubscriptionSettings.SearchSettings { Criteria = criteria },
                Download = new Providers.Mediathek.Configuration.SubscriptionSettings.DownloadSettings { UseStreamingUrlFiles = useStrm }
            };

            mediathek.Subscriptions.Add(existing);
            _configProvider.Save();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _subscriptionProcessor.ProcessSubscriptionAsync(existing, CancellationToken.None).ConfigureAwait(false);
                if (mediathek.EnableMediathekSeerrBridge)
                {
                    await _seerrNotification.TriggerRecentlyAddedScanAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background smart request provisioning failed for '{Name}'", existing.Name);
            }
        });

        return Accepted(new
        {
            Status = "Queued",
            SubscriptionId = existing.Id,
            existing.Name,
            UseStrm = existing.Download.UseStreamingUrlFiles
        });
    }

    private async Task<List<object>> FetchTopStreamsAsync(
        Providers.Mediathek.Configuration.PluginConfiguration mediathek,
        CancellationToken cancellationToken)
    {
        var channels = (mediathek.MediathekTrendingChannels ?? "ARD,ZDF,ARTE.DE,3Sat")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var query = new ApiQueryDto
        {
            Queries = channels.Length > 0
                ? new System.Collections.ObjectModel.Collection<QueryFieldsDto> { new() { Fields = new System.Collections.ObjectModel.Collection<QueryFieldType> { QueryFieldType.Channel }, Query = string.Join(" ", channels) } }
                : new System.Collections.ObjectModel.Collection<QueryFieldsDto>(),
            SortBy = SortBy.Timestamp,
            SortOrder = SortOrder.Desc,
            Future = false,
            Size = Math.Clamp(mediathek.MediathekTrendingLimit, 1, 30),
            Offset = 0
        };

        try
        {
            var res = await _apiClient.SearchAsync(query, cancellationToken).ConfigureAwait(false);
            return res.Results.Select(r => (object)new
            {
                r.Id,
                Name = string.IsNullOrWhiteSpace(r.Topic) ? r.Title : $"{r.Topic}: {r.Title}",
                r.Topic,
                r.Channel,
                Overview = r.Description,
                r.Duration,
                r.Timestamp,
                StreamUrl = r.VideoUrls?.OrderByDescending(v => (int)v.Quality).FirstOrDefault()?.Url
            }).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to fetch Mediathek Top Streams");
            return new List<object>();
        }
    }

    private async Task<List<object>> FetchRecommendedAsync(
        Providers.Mediathek.Configuration.PluginConfiguration mediathek,
        CancellationToken cancellationToken)
    {
        var seedTopics = mediathek.Subscriptions
            .Where(s => s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
            .Select(s => s.Name)
            .Take(3)
            .ToList();

        var searchQuery = seedTopics.Count > 0 ? string.Join(" ", seedTopics) : "Dokumentation Reportage";
        var query = new ApiQueryDto
        {
            Queries = new System.Collections.ObjectModel.Collection<QueryFieldsDto>
            {
                new() { Fields = new System.Collections.ObjectModel.Collection<QueryFieldType> { QueryFieldType.Topic, QueryFieldType.Title }, Query = searchQuery }
            },
            SortBy = SortBy.Timestamp,
            SortOrder = SortOrder.Desc,
            Future = false,
            Size = Math.Clamp(mediathek.MediathekTrendingLimit, 1, 20),
            Offset = 0
        };

        try
        {
            var res = await _apiClient.SearchAsync(query, cancellationToken).ConfigureAwait(false);
            return res.Results.Select(r => (object)new
            {
                r.Id,
                Name = string.IsNullOrWhiteSpace(r.Topic) ? r.Title : $"{r.Topic}: {r.Title}",
                r.Topic,
                r.Channel,
                Overview = r.Description,
                r.Duration,
                r.Timestamp,
                StreamUrl = r.VideoUrls?.OrderByDescending(v => (int)v.Quality).FirstOrDefault()?.Url
            }).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to fetch Mediathek recommendations");
            return new List<object>();
        }
    }
}

/// <summary>
/// Request payload for Mediathek smart requesting.
/// </summary>
public sealed class MediathekSmartRequestDto
{
    /// <summary>Gets or sets the optional display name for the subscription.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the search query (topic or title).</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional channel filter (e.g. ARD, ZDF, ARTE.DE).</summary>
    public string? Channel { get; set; }

    /// <summary>Gets or sets whether to use .strm files instead of downloading.</summary>
    public bool? UseStrm { get; set; }
}
