using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;

namespace Jellyfin.Plugin.StreamHub.Providers.Misc;

/// <summary>
/// Represents a normalized video entry from a direct Misc provider.
/// </summary>
public sealed record MiscVideoItem(
    string Provider,
    string ExternalId,
    string Title,
    string Description,
    string ThumbnailUrl,
    int DurationSeconds,
    string Creator,
    IReadOnlyList<string> Tags,
    DateTimeOffset? PublishedAt);

/// <summary>
/// Represents a resolved ad-free direct stream URL and optional headers.
/// </summary>
public sealed record MiscResolvedStream(
    string Url,
    bool IsHls,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// Direct JSON/HTTP provider contract for the isolated Misc module (zero Consumet).
/// </summary>
public interface IMiscVideoProvider
{
    /// <summary>Gets the canonical lowercase provider identifier ("eporner", "redtube", "hentai").</summary>
    string ProviderId { get; }

    /// <summary>Determines whether this provider is enabled in the given plugin configuration.</summary>
    bool IsEnabled(PluginConfiguration config);

    /// <summary>Searches videos by keyword.</summary>
    Task<IReadOnlyList<MiscVideoItem>> SearchAsync(string query, int limit, CancellationToken cancellationToken);

    /// <summary>Lists videos for a specific creator, star, or studio.</summary>
    Task<IReadOnlyList<MiscVideoItem>> GetCreatorVideosAsync(string creator, int limit, CancellationToken cancellationToken);

    /// <summary>Fetches top/trending videos.</summary>
    Task<IReadOnlyList<MiscVideoItem>> GetTopTrendingAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Fetches a single video by provider ID or URL.</summary>
    Task<MiscVideoItem?> GetByIdOrUrlAsync(string idOrUrl, CancellationToken cancellationToken);

    /// <summary>Resolves a fresh, ad-free MP4 or HLS stream URL on playback.</summary>
    Task<MiscResolvedStream?> ResolveStreamAsync(string externalId, bool adFreeFiltering, CancellationToken cancellationToken);
}

/// <summary>
/// Filters out ad-network URLs, preroll redirects, and HLS ad-insertion segments.
/// </summary>
public static class MiscAdFilterHelper
{
    private static readonly string[] BlockedHostsAndMarkers =
    [
        "doubleclick.net",
        "googlesyndication.com",
        "trafficjunky",
        "exoclick",
        "juicyads",
        "popads",
        "adserver",
        "adservice",
        "preroll",
        "midroll",
        "vast.xml",
        "/ads/",
        "clickadu",
        "hilltopads"
    ];

    /// <summary>
    /// Returns true if the URL appears to be a clean media stream rather than an ad/tracker URL.
    /// </summary>
    public static bool IsCleanMediaUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var lower = url.ToLowerInvariant();
        return !BlockedHostsAndMarkers.Any(marker => lower.Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>
    /// Strips known ad-insertion segments from an HLS media playlist while preserving main content segments.
    /// </summary>
    public static string StripHlsAdSegments(string m3u8Content)
    {
        if (string.IsNullOrWhiteSpace(m3u8Content))
        {
            return m3u8Content;
        }

        var lines = m3u8Content.Split('\n');
        var output = new List<string>(lines.Length);
        var skipUntilNextContent = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("#EXT-X-CUE-OUT", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("#EXT-X-DATERANGE", StringComparison.OrdinalIgnoreCase) && line.Contains("SCTE35", StringComparison.OrdinalIgnoreCase))
            {
                skipUntilNextContent = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-CUE-IN", StringComparison.OrdinalIgnoreCase))
            {
                skipUntilNextContent = false;
                continue;
            }

            if (skipUntilNextContent)
            {
                continue;
            }

            if (!line.StartsWith('#') && line.Length > 0 &&
                BlockedHostsAndMarkers.Any(m => line.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                // Drop preceding #EXTINF if we just added it for this ad segment.
                if (output.Count > 0 && output[^1].StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
                {
                    output.RemoveAt(output.Count - 1);
                }

                continue;
            }

            output.Add(line);
        }

        return string.Join('\n', output);
    }

    /// <summary>
    /// Extracts a numeric quality rank (e.g. 1080, 720) from a label or URL.
    /// </summary>
    public static int ParseQualityRank(string? labelOrUrl)
    {
        if (string.IsNullOrWhiteSpace(labelOrUrl))
        {
            return 0;
        }

        var match = Regex.Match(labelOrUrl, @"(\d{3,4})p", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        return match.Success && int.TryParse(match.Groups[1].Value, out var q) ? q : 0;
    }
}
