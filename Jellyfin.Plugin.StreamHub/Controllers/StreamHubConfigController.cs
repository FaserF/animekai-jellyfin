using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers;
using Jellyfin.Plugin.StreamHub.Services.Newsletter;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// Programmatic configuration and module management API for StreamHub.
/// </summary>
[ApiController]
[Route("StreamHub")]
[Authorize(Policy = Policies.RequiresElevation)]
public class StreamHubConfigController : ControllerBase
{
    private readonly IEnumerable<IAnimeStreamProvider> _providers;
    private readonly JellyfinNewsletterService _newsletterService;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamHubConfigController"/> class.
    /// </summary>
    public StreamHubConfigController(
        IEnumerable<IAnimeStreamProvider> providers,
        JellyfinNewsletterService newsletterService)
    {
        _providers = providers;
        _newsletterService = newsletterService;
    }

    /// <summary>
    /// Returns the full StreamHub plugin configuration.
    /// </summary>
    [HttpGet("Config")]
    public ActionResult GetConfig()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return Ok(config);
    }

    /// <summary>
    /// Partially updates StreamHub plugin configuration (including nested Mediathek options) via JSON merge.
    /// </summary>
    [HttpPatch("Config")]
    public ActionResult PatchConfig([FromBody] JsonElement patch)
    {
        if (Plugin.Instance == null)
        {
            return StatusCode(503, new { Message = "Plugin instance not initialized." });
        }

        if (patch.ValueKind != JsonValueKind.Object)
        {
            return BadRequest(new { Message = "JSON object expected." });
        }

        var currentJson = JsonSerializer.Serialize(Plugin.Instance.Configuration);
        var currentNode = JsonNode.Parse(currentJson)?.AsObject() ?? new JsonObject();
        var patchNode = JsonNode.Parse(patch.GetRawText())?.AsObject();
        if (patchNode != null)
        {
            MergeJsonObjects(currentNode, patchNode);
        }

        var updated = JsonSerializer.Deserialize<PluginConfiguration>(currentNode.ToJsonString());
        if (updated == null)
        {
            return BadRequest(new { Message = "Invalid configuration payload." });
        }

        Plugin.Instance.UpdateConfiguration(updated);
        Plugin.Instance.SaveConfiguration();
        Plugin.RaiseConfigurationSaved();
        return Ok(Plugin.Instance.Configuration);
    }

    /// <summary>
    /// Lists all registered StreamHub modules/providers grouped by category.
    /// </summary>
    [HttpGet("Modules")]
    public ActionResult GetModules()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var modules = _providers.Select(p => new
        {
            p.ProviderId,
            p.DisplayName,
            Category = p.Category.ToString(),
            Enabled = p.IsEnabled(config)
        }).ToList();

        return Ok(modules);
    }

    /// <summary>
    /// Enables or disables a specific StreamHub provider module via API.
    /// </summary>
    [HttpPost("Modules/{providerId}/Toggle")]
    public ActionResult ToggleModule(string providerId, [FromQuery] bool? enabled = null)
    {
        if (Plugin.Instance == null)
        {
            return StatusCode(503, new { Message = "Plugin instance not initialized." });
        }

        var config = Plugin.Instance.Configuration;
        bool newState;
        switch (providerId.Trim().ToLowerInvariant())
        {
            case "rezero":
                newState = enabled ?? !config.EnableRezero;
                config.EnableRezero = newState;
                break;
            case "onepace":
                newState = enabled ?? !config.EnableOnePace;
                config.EnableOnePace = newState;
                break;
            case "narutokai":
                newState = enabled ?? !config.EnableNarutoKai;
                config.EnableNarutoKai = newState;
                break;
            case "bleachkai":
                newState = enabled ?? !config.EnableBleachKai;
                config.EnableBleachKai = newState;
                break;
            case "consumet":
                newState = enabled ?? !config.EnableConsumet;
                config.EnableConsumet = newState;
                break;
            case "movietv":
            case "moviestv":
                newState = enabled ?? !(config.EnableMoviesProvider || config.EnableTvProvider);
                config.EnableMoviesProvider = newState;
                config.EnableTvProvider = newState;
                break;
            case "cloudstream":
                newState = enabled ?? !config.EnableVirtualCatalogMode;
                config.EnableVirtualCatalogMode = newState;
                break;
            case "mediathek":
                newState = enabled ?? !config.Mediathek.EnableMediathek;
                config.Mediathek.EnableMediathek = newState;
                break;
            default:
                return NotFound(new { Message = $"Unknown provider '{providerId}'." });
        }

        Plugin.Instance.SaveConfiguration();
        Plugin.RaiseConfigurationSaved();
        return Ok(new { ProviderId = providerId, Enabled = newState });
    }

    /// <summary>
    /// Renders a newsletter HTML preview without sending an email.
    /// </summary>
    [HttpGet("Newsletter/Preview")]
    public async Task<ActionResult> PreviewNewsletter(
        [FromQuery] int? days = null,
        [FromQuery] string? sinceDate = null,
        CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var sinceUtc = ParseSinceDate(sinceDate);
        var (subject, html, movies, series, periodStart, periodEnd) = await _newsletterService.PreviewNewsletterAsync(
            config,
            observedDaysOverride: days,
            sinceUtcOverride: sinceUtc,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            Subject = subject,
            Html = html,
            Movies = movies,
            Series = series,
            PeriodStartUtc = periodStart,
            PeriodEndUtc = periodEnd
        });
    }

    /// <summary>
    /// Sends a one-time test newsletter email to the specified recipient without updating last-sent state.
    /// </summary>
    [HttpPost("Newsletter/Test")]
    public async Task<ActionResult> SendTestNewsletter(
        [FromQuery] string? recipient = null,
        [FromQuery] int? days = null,
        [FromQuery] string? sinceDate = null,
        CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var sinceUtc = ParseSinceDate(sinceDate);
        var (sent, movies, series, msg) = await _newsletterService.SendNewsletterAsync(
            config,
            recipientOverride: recipient,
            observedDaysOverride: days,
            updateLastSent: false,
            cancellationToken: cancellationToken,
            sinceUtcOverride: sinceUtc).ConfigureAwait(false);
        return Ok(new { Sent = sent, Movies = movies, Series = series, Message = msg });
    }

    private static DateTime? ParseSinceDate(string? sinceDate)
    {
        if (string.IsNullOrWhiteSpace(sinceDate))
        {
            return null;
        }

        if (DateTime.TryParse(sinceDate, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static void MergeJsonObjects(JsonObject target, JsonObject patch)
    {
        foreach (var kvp in patch)
        {
            if (kvp.Value is JsonObject patchChild && target[kvp.Key] is JsonObject targetChild)
            {
                MergeJsonObjects(targetChild, patchChild);
            }
            else
            {
                target[kvp.Key] = kvp.Value?.DeepClone();
            }
        }
    }
}
