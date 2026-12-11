using System.Text.RegularExpressions;
using Jellyfin.Plugin.StreamHub.Features.Streaming.Configuration;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

public sealed class ArtworkAccess(IAuthorizationContext authorization)
{
    public static bool IsImage(HttpContext context) =>
        (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        && Regex.IsMatch(context.Request.Path.Value ?? "", @"^/Items/[a-fA-F0-9-]+/Images/", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    public async Task<bool> AllowsAsync(HttpContext context)
    {
        if (IsImage(context))
        {
            return true;
        }

        var auth = await authorization.GetAuthorizationInfo(context);
        return auth.IsAuthenticated && StreamingRuntime.Allows(auth.UserId);
    }
}
