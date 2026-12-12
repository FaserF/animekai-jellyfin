using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.StreamHub.Configuration;

/// <summary>
/// Optional isolated miscellaneous media module configuration (disabled by default).
/// </summary>
public partial class PluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether the optional isolated Misc module is enabled.
    /// Defaults to false.
    /// </summary>
    public bool EnableMiscModule { get; set; } = false;

    /// <summary>
    /// Gets or sets the dedicated Jellyfin library display name.
    /// Defaults to "Z-Misc" so it sorts at the end of the library list.
    /// </summary>
    public string MiscLibraryName { get; set; } = "Z-Misc";

    /// <summary>
    /// Gets or sets the dedicated storage directory where Misc .strm and .nfo files are written.
    /// </summary>
    public string MiscStoragePath { get; set; } = "/data/z-misc";

    /// <summary>
    /// Gets or sets the automatic tag applied to every synced Misc item and blocked for non-whitelisted users.
    /// </summary>
    public string MiscItemTag { get; set; } = "hidden-user";

    /// <summary>
    /// Gets or sets the comma-separated list of Jellyfin usernames allowed to view the dedicated library and tag.
    /// If empty, all users are blocked.
    /// </summary>
    public string MiscAllowedUsernames { get; set; } = "Fabian";

    /// <summary>
    /// Gets or sets a value indicating whether test mode is active, capping total synced items to 1.
    /// </summary>
    public bool MiscTestModeMaxOneItem { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of items synced per manual subscription when test mode is disabled.
    /// </summary>
    public int MiscMaxItemsPerSubscription { get; set; } = 10;

    /// <summary>
    /// Gets or sets a value indicating whether Eporner (official public JSON API) is enabled.
    /// </summary>
    public bool EnableEporner { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether RedTube (official public JSON API) is enabled.
    /// </summary>
    public bool EnableRedTube { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether Pornhub (official public JSON API) is enabled.
    /// </summary>
    public bool EnablePornhub { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether the optional Hentai provider (direct JSON/HTTP) is enabled.
    /// </summary>
    public bool EnableHentai { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether ad-free stream filtering and HLS ad-segment stripping are enabled.
    /// </summary>
    public bool MiscAdFreeFiltering { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether titles, plots, and covers should be replaced with
    /// harmless, neutral yet uniquely mappable placeholders (e.g., "Archive Clip [EP-abc123]").
    /// Defaults to false.
    /// </summary>
    public bool MiscDisguiseMetadata { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether top/trending recommendations should also be synced from enabled providers.
    /// </summary>
    public bool MiscSyncTopRecommendations { get; set; } = false;

    /// <summary>
    /// Gets or sets the maximum number of top recommendations to sync when enabled (overridden to 1 in test mode).
    /// </summary>
    public int MiscTopRecommendationsLimit { get; set; } = 10;

    /// <summary>
    /// Gets or sets the manual subscriptions for the isolated Misc module.
    /// </summary>
    public List<MiscSubscription> MiscSubscriptions { get; set; } = new();
}

/// <summary>
/// Represents a manual subscription entry for the isolated Misc module.
/// </summary>
public sealed class MiscSubscription
{
    /// <summary>
    /// Gets or sets the unique subscription identifier.
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Gets or sets the target provider ("Eporner", "RedTube", "Hentai", or "All").
    /// </summary>
    public string Provider { get; set; } = "Eporner";

    /// <summary>
    /// Gets or sets the subscription type ("Keyword", "Creator", or "VideoUrl").
    /// </summary>
    public string Type { get; set; } = "Keyword";

    /// <summary>
    /// Gets or sets the search query, creator/star name, or video URL/ID.
    /// </summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional display label.
    /// </summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether this subscription is active.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
