using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Media;

namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Metadata;

/// <summary>
/// Service for generating NFO metadata files.
/// </summary>
public interface INfoService
{
    /// <summary>
    /// Creates an NFO file for the specified video.
    /// </summary>
    /// <param name="item">The NFO item to create.</param>
    void CreateNfo(NfoDTO item);
}
