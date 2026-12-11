using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Models;
using Jellyfin.Plugin.StreamHub.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// REST API controller for Rclone-to-AnimeKai .strm migration and dry-run analysis.
/// </summary>
[ApiController]
[Route("StreamHub/Migration")]
[Route("AnimeKai/Migration")]
[Authorize(Policy = Policies.RequiresElevation)]
public class MigrationController : ControllerBase
{
    private readonly AnimeRcloneMigrationService _migrationService;
    private readonly DirectStrmMigrationService _directStrmMigration;
    private readonly ILogger<MigrationController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MigrationController"/> class.
    /// </summary>
    public MigrationController(
        AnimeRcloneMigrationService migrationService,
        DirectStrmMigrationService directStrmMigration,
        ILogger<MigrationController> logger)
    {
        _migrationService = migrationService;
        _directStrmMigration = directStrmMigration;
        _logger = logger;
    }

    /// <summary>
    /// Scans rclone/cloud_pool for anime series &amp; movies, compares quality/languages with AnimeKai,
    /// and returns a non-destructive dry-run migration plan with warnings.
    /// </summary>
    [HttpPost("DryRun")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<MigrationReport>> RunDryRun([FromBody] MigrationDryRunRequest? request, CancellationToken cancellationToken)
    {
        var req = request ?? new MigrationDryRunRequest();
        _logger.LogInformation("Starting AnimeKai rclone migration Dry-Run for {SourceRoot}...", req.SourceRoot);
        var report = await _migrationService.RunDryRunAsync(req, cancellationToken).ConfigureAwait(false);
        return Ok(report);
    }

    /// <summary>
    /// Returns the most recent migration dry-run or execution report.
    /// </summary>
    [HttpGet("Report")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<MigrationReport> GetLatestReport()
    {
        var report = _migrationService.GetLatestReport();
        return report == null ? NotFound(new { Message = "No migration report available yet. Run DryRun first." }) : Ok(report);
    }

    [HttpPost("ConsumetToDirect")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<DirectMigrationReport>> MigrateConsumetToDirect(
        [FromQuery] bool dryRun = true,
        CancellationToken cancellationToken = default)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var report = await _directStrmMigration.MigrateConsumetToDirectAsync(cfg, dryRun, cancellationToken).ConfigureAwait(false);
        return Ok(report);
    }

    /// <summary>
    /// Executes a confirmed migration for a prior dry-run PlanId, deleting migrated source files only after .strm verification.
    /// </summary>
    [HttpPost("Execute")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MigrationReport>> Execute([FromBody] MigrationExecuteRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var report = await _migrationService.ExecuteMigrationAsync(request, cancellationToken).ConfigureAwait(false);
            return Ok(report);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { Message = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { Message = ex.Message });
        }
    }
}
