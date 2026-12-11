using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

[ApiController]
[Route("StreamHub/Internal/Stream")]
public sealed class StreamController(StreamRelay relay) : ControllerBase
{
    [AllowAnonymous, HttpGet("{ticket}"), HttpHead("{ticket}")]
    public async Task Stream(string ticket)
    {
        try
        {
            await relay.ServeFileAsync(HttpContext, ticket);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
        }
    }

    [AllowAnonymous, HttpGet("{ticket}/master.m3u8"), HttpHead("{ticket}/master.m3u8")]
    public Task Master(string ticket) => relay.ServeMasterAsync(HttpContext, ticket);

    [AllowAnonymous, HttpGet("{ticket}/p/{index:int}.{ext:length(2,6)}"), HttpHead("{ticket}/p/{index:int}.{ext:length(2,6)}")]
    public Task Part(string ticket, int index) => relay.ServePartAsync(HttpContext, ticket, index);

    [AllowAnonymous, HttpGet("{ticket}/sub/{index:int}.vtt")]
    public Task Subtitle(string ticket, int index, [FromQuery] string key) =>
        relay.ServeSubtitleAsync(HttpContext, ticket, index, key ?? string.Empty);
}
