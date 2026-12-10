using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Controllers;

/// <summary>
/// REST API controller for universal VPN status and on-demand startup.
/// </summary>
[ApiController]
[Route("StreamHub/Vpn")]
[Route("AnimeKai/Vpn")]
[Authorize(Policy = Policies.RequiresElevation)]
public class VpnController : ControllerBase
{
    private readonly VpnRoutingService _vpnService;

    public VpnController(VpnRoutingService vpnService)
    {
        _vpnService = vpnService;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> GetStatus(CancellationToken cancellationToken)
        => Ok(await _vpnService.GetStatusAsync(Config, cancellationToken).ConfigureAwait(false));

    [HttpPost("Start")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> StartVpn(CancellationToken cancellationToken)
    {
        var started = await _vpnService.EnsureStartedAsync(Config, cancellationToken).ConfigureAwait(false);
        var status = await _vpnService.GetStatusAsync(Config, cancellationToken).ConfigureAwait(false);
        return Ok(new { Started = started, Status = status });
    }
}
