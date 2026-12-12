using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Services.Misc;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// Admin endpoints for managing the optional isolated Misc module.
/// </summary>
[ApiController]
[Route("StreamHub/Misc")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class MiscController(
    MiscSyncService syncService,
    MiscLibraryService libraryService) : ControllerBase
{
    /// <summary>
    /// Triggers a manual sync of configured Misc subscriptions and top recommendations.
    /// </summary>
    [HttpPost("Sync")]
    public async Task<IActionResult> SyncAsync(CancellationToken cancellationToken)
    {
        var count = await syncService.SyncAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new { synced = count });
    }

    /// <summary>
    /// Ensures the dedicated library exists and enforces user isolation permissions immediately.
    /// </summary>
    [HttpPost("EnforceIsolation")]
    public async Task<IActionResult> EnforceIsolationAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.EnableMiscModule)
        {
            return Ok(new { enforced = false, reason = "disabled" });
        }

        var libraryId = await libraryService.EnsureDedicatedLibraryAsync(config, cancellationToken).ConfigureAwait(false);
        await libraryService.EnforceUserIsolationAsync(config, libraryId, cancellationToken).ConfigureAwait(false);
        return Ok(new { enforced = true, libraryId });
    }
}
