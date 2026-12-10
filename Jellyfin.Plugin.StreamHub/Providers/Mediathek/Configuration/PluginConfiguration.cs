using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration.Groups;

namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;

/// <summary>
/// Mediathek provider configuration (ported from MediathekViewDL with StreamHub parity extensions).
/// </summary>
[System.Xml.Serialization.XmlType("MediathekConfiguration")]
public class PluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        Subscriptions = new Collection<Subscription>();
    }

    /// <summary>
    /// Gets or sets a value indicating whether the Mediathek provider is enabled.
    /// </summary>
    public bool EnableMediathek { get; set; } = false;

    /// <summary>
    /// Gets or sets the Mediathek sync mode ("Stream" for .strm pointers, or "Download" for local video downloads).
    /// </summary>
    public string MediathekSyncMode { get; set; } = "Stream";

    /// <summary>
    /// Gets or sets a value indicating whether Mediathek TV/Movie paths are automatically registered in Jellyfin libraries.
    /// </summary>
    public bool AutoRegisterMediathekLibraryPath { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Mediathek AI/curated recommendations are enabled.
    /// </summary>
    public bool EnableMediathekRecommendations { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether Mediathek Top Streams / Trending sync is enabled.
    /// </summary>
    public bool EnableMediathekTrending { get; set; } = false;

    /// <summary>
    /// Gets or sets the maximum number of Top Streams / Trending items to surface for Mediathek.
    /// </summary>
    public int MediathekTrendingLimit { get; set; } = 15;

    /// <summary>
    /// Gets or sets comma-separated Mediathek channels for Top Streams / Trending (e.g. "ARD,ZDF,ARTE.DE,3Sat").
    /// </summary>
    public string MediathekTrendingChannels { get; set; } = "ARD,ZDF,ARTE.DE,3Sat";

    /// <summary>
    /// Gets or sets a value indicating whether Mediathek Home Screen Sections (Recommended &amp; Top Streams) are enabled.
    /// </summary>
    public bool EnableMediathekHomeSections { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether Seerr request &amp; notification bridge is enabled for Mediathek.
    /// </summary>
    public bool EnableMediathekSeerrBridge { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether Newznab/SABnzbd Arr bridge is enabled for Mediathek.
    /// </summary>
    public bool EnableMediathekNewznab { get; set; } = false;

    /// <summary>
    /// Gets or sets the version of the configuration.
    /// </summary>
    public int ConfigVersion { get; set; }

    /// <summary>
    /// Gets or sets the configuration paths.
    /// </summary>
    public ConfigurationPaths Paths { get; set; } = new();

    /// <summary>
    /// Gets or sets the download options.
    /// </summary>
    public DownloadOptions Download { get; set; } = new();

    /// <summary>
    /// Gets or sets the search options.
    /// </summary>
    public SearchOptions Search { get; set; } = new();

    /// <summary>
    /// Gets or sets the network options.
    /// </summary>
    public NetworkOptions Network { get; set; } = new();

    /// <summary>
    /// Gets or sets the maintenance options.
    /// </summary>
    public MaintenanceOptions Maintenance { get; set; } = new();

    /// <summary>
    /// Gets or sets the subscription default values.
    /// </summary>
    public SubscriptionDefaults SubscriptionDefaults { get; set; } = new();

    /// <summary>
    /// Gets or sets the missing episodes sync options.
    /// </summary>
    public MissingEpisodesOptions MissingEpisodes { get; set; } = new();

    /// <summary>
    /// Gets or sets the dedicated virtual streaming library options.
    /// </summary>
    public VirtualLibraryOptions VirtualLibrary { get; set; } = new();

    /// <summary>
    /// Gets or sets the multi-source instance merging options.
    /// </summary>
    public MediaMergingOptions Merging { get; set; } = new();

    /// <summary>
    /// Gets or sets the federation and external integration options (Seerr, Fast MediaSource).
    /// </summary>
    public FederationEnhancementsOptions Federation { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether the setup wizard has been completed.
    /// </summary>
    public bool WizardCompleted { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether dynamic external links to ARD / ZDF Mediathek are displayed in Jellyfin UI.
    /// </summary>
    public bool EnableExternalUrlProvider { get; set; }

    /// <summary>
    /// Gets the list of smart subscriptions / requested shows for Mediathek.
    /// </summary>
    public Collection<Subscription> Subscriptions { get; init; }

    /// <summary>
    /// Gets or sets the timestamp of the last job run.
    /// </summary>
    public DateTime LastRun { get; set; }

    /// <summary>
    /// Gets the list of allowed download domains.
    /// </summary>
    public HashSet<string> AllowedDomains => new(StringComparer.OrdinalIgnoreCase)
    {
        "akamaihd.net",
        "akamaized.net",
        "apa.at",
        "ard-mcdn.de",
        "ard.de",
        "ardmediathek.de",
        "br.de",
        "daserste.de",
        "orf.at",
        "srf.ch",
        "zdf.de",
        "kika.de",
        "arte.tv",
        "3sat.de",
        "phoenix.de",
        "mdr.de",
        "ndr.de",
        "wdr.de",
        "swr.de",
        "hr.de",
        "rbb-online.de",
        "sr.de",
        "radiobremen.de"
    };
}
