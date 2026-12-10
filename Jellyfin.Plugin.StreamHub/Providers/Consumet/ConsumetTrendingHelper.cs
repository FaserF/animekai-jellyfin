using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Providers.Consumet;

/// <summary>
/// Manages rotating trending/popular Consumet anime feeds, folder markers (.trending-managed),
/// pinning via subscribed shows, and grace-period pruning.
/// </summary>
public static class ConsumetTrendingHelper
{
    /// <summary>
    /// Marker filename stored in auto-synced trending series folders.
    /// </summary>
    public const string MarkerFileName = ".trending-managed";

    /// <summary>
    /// Fetches trending anime slugs from the Consumet proxy endpoint.
    /// </summary>
    public static async Task<List<string>> FetchTrendingSlugsAsync(
        HttpClient httpClient,
        string baseUrl,
        string provider,
        string feed,
        int limit,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var safeFeed = string.IsNullOrWhiteSpace(feed) ? "top-airing" : feed.Trim().ToLowerInvariant();
        var clampedLimit = Math.Clamp(limit, 1, 40);
        var url = $"{baseUrl}anime/{Uri.EscapeDataString(provider)}/trending?feed={Uri.EscapeDataString(safeFeed)}&limit={clampedLimit}";
        try
        {
            using var resp = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                logger.LogWarning("Consumet trending feed {Feed} returned {Status} at {Url}", safeFeed, resp.StatusCode, url);
                return new List<string>();
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<ConsumetTrendingResponse>(json);
            return parsed?.Slugs?
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(clampedLimit)
                .ToList() ?? new List<string>();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch Consumet trending feed {Feed} from {Url}", safeFeed, url);
            return new List<string>();
        }
    }

    /// <summary>
    /// Writes or refreshes the .trending-managed marker for a trending-only series,
    /// or removes it if the slug is pinned in subscribed shows.
    /// </summary>
    public static void UpdateTrendingMarker(string showDir, string slug, bool isSubscribed, bool existedBefore = false)
    {
        if (string.IsNullOrWhiteSpace(showDir) || !Directory.Exists(showDir))
        {
            return;
        }

        var markerPath = Path.Combine(showDir, MarkerFileName);
        if (isSubscribed)
        {
            if (File.Exists(markerPath))
            {
                File.Delete(markerPath);
            }

            return;
        }

        // Never mark pre-existing non-trending folders (e.g. One Pace, Re:Zero, manual shows) for auto-pruning.
        if (existedBefore && !File.Exists(markerPath))
        {
            return;
        }

        var marker = new TrendingMarker(slug, DateTime.UtcNow);
        File.WriteAllText(markerPath, JsonSerializer.Serialize(marker));
    }

    /// <summary>
    /// Prunes trending-managed folders whose slug is no longer in the active trending feed
    /// and has exceeded the configured grace period, unless pinned in subscribed shows.
    /// </summary>
    public static int PruneExpiredTrendingFolders(
        IEnumerable<string> rootDirs,
        IReadOnlySet<string> subscribedSlugs,
        IReadOnlySet<string> activeTrendingSlugs,
        int graceDays,
        ILogger logger,
        DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var effectiveGrace = Math.Max(0, graceDays);
        var pruned = 0;

        foreach (var root in rootDirs.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var dir in Directory.GetDirectories(root))
            {
                var markerPath = Path.Combine(dir, MarkerFileName);
                if (!File.Exists(markerPath))
                {
                    continue;
                }

                var marker = TryReadMarker(markerPath);
                if (marker == null || string.IsNullOrWhiteSpace(marker.Slug))
                {
                    continue;
                }

                if (subscribedSlugs.Contains(marker.Slug))
                {
                    File.Delete(markerPath);
                    continue;
                }

                if (activeTrendingSlugs.Contains(marker.Slug))
                {
                    continue;
                }

                if ((now - marker.LastSeenUtc).TotalDays >= effectiveGrace)
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        pruned++;
                        logger.LogInformation("Pruned expired trending anime folder {Dir} (slug {Slug}, lastSeen {LastSeen:u})", dir, marker.Slug, marker.LastSeenUtc);
                    }
                    catch (IOException ex)
                    {
                        logger.LogWarning(ex, "Could not delete expired trending folder {Dir}", dir);
                    }
                }
            }
        }

        return pruned;
    }

    /// <summary>
    /// Reads a .trending-managed marker file if valid.
    /// </summary>
    public static TrendingMarker? TryReadMarker(string markerPath)
    {
        try
        {
            var json = File.ReadAllText(markerPath);
            return JsonSerializer.Deserialize<TrendingMarker>(json);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// JSON payload persisted in .trending-managed.
    /// </summary>
    public sealed record TrendingMarker(
        [property: JsonPropertyName("slug")] string Slug,
        [property: JsonPropertyName("lastSeenUtc")] DateTime LastSeenUtc);

    private sealed class ConsumetTrendingResponse
    {
        [JsonPropertyName("feed")] public string? Feed { get; set; }
        [JsonPropertyName("slugs")] public List<string>? Slugs { get; set; }
    }
}
