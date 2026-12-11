using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming.Configuration;

/// <summary>
/// Library link entry placing a StreamHub entry at the top of an existing Jellyfin library.
/// </summary>
public sealed class StreamingLibraryLink
{
    public string LibraryId { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
}

/// <summary>
/// Configuration for StreamHub direct streaming channels (Anime, Movies &amp; TV, Lossless Music),
/// OpenSubsonic API, playlist import, and catalog caching.
/// All external providers default to false until explicitly enabled by an administrator.
/// </summary>
public sealed class StreamingConfiguration
{
    public bool EnableStreamingChannels { get; set; }
    public string[] AllowedUserIds { get; set; } = [];

    // Direct Anime Sources (off by default)
    public bool EnableHiAnime { get; set; }
    public bool EnableAnimeGg { get; set; }
    public bool EnableAnimeHeaven { get; set; }
    public bool AnimeProviderFallback { get; set; } = true;
    public bool PrepareNextEpisode { get; set; } = true;
    public bool HideAdultContent { get; set; } = true;
    public bool HideEcchiContent { get; set; } = true;
    public int MetadataCacheMinutes { get; set; } = 60;

    // Direct Movies & TV Sources (off by default)
    public bool EnableFilmChannel { get; set; }
    public bool EnableFlixHq { get; set; }
    public bool EnableVidly { get; set; }
    public bool EnableAstra { get; set; }
    public bool EnableVidBolt { get; set; }
    public bool EnablePunkflix { get; set; }
    public bool EnableVidRift { get; set; }
    public bool EnableRive { get; set; }
    public int FilmMaxHeight { get; set; }
    public bool FilmPreferH264 { get; set; } = true;
    public string TmdbApiKey { get; set; } = string.Empty;

    // Lossless Music & OpenSubsonic (off by default)
    public bool EnableMusicChannel { get; set; }
    public string MusicApiUrl { get; set; } = string.Empty;
    public bool MusicPreferExplicit { get; set; } = true;
    public bool EnableOnlineSearch { get; set; } = true;
    public string StreamingNavigationMode { get; set; } = "Channels";
    public List<StreamingLibraryLink> StreamingLibraryLinks { get; set; } = [];
    public bool EnableMonochrome { get; set; }
    public string[] MusicPlayOrder { get; set; } = ["monochrome", "youtube"];
    public string[] MusicSearchOrder { get; set; } = ["monochrome", "deezer"];
    public bool MusicPrefetch { get; set; } = true;
    public bool EnableDeezer { get; set; }
    public bool EnablePlaylistImport { get; set; }
    public bool ImportSpotifyLinks { get; set; }
    public int MusicCacheMb { get; set; } = 4096;
    public bool MusicAllowLossy { get; set; } = true;
    public bool EnableYouTubeMusic { get; set; }
    public string YtDlpPath { get; set; } = string.Empty;
    public string DenoPath { get; set; } = string.Empty;
    public string YouTubeProxy { get; set; } = string.Empty;
    public string MusicLibraryFolder { get; set; } = string.Empty;
    public string LastFmApiKey { get; set; } = string.Empty;
    public bool EnableSubsonic { get; set; }
    public bool SubsonicPreferLossless { get; set; } = true;
    public SubsonicPassword[] SubsonicPasswords { get; set; } = [];
    public int CacheRevision { get; set; }
}

/// <summary>
/// Static helpers for accessing <see cref="StreamingConfiguration"/> and user authorization.
/// </summary>
public static class StreamingRuntime
{
    public static StreamingConfiguration Config =>
        Plugin.Instance?.Configuration?.Streaming ?? new StreamingConfiguration();

    public static string[] Ordered(string[]? saved, params string[] known) =>
        (saved ?? []).Where(s => known.Contains(s)).Concat(known).Distinct().ToArray();

    public static bool Allows(Guid id) =>
        id != Guid.Empty
        && Config is { EnableStreamingChannels: true } c
        && c.AllowedUserIds.Any(value => Guid.TryParse(value, out var allowed) && allowed == id);
}
