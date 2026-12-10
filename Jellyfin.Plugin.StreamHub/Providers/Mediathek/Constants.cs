namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek;

/// <summary>
/// Contains global constants for the Mediathek provider module.
/// </summary>
public static class Constants
{
    /// <summary>
    /// The Category for the Scheduled Tasks of the Mediathek module.
    /// </summary>
    public const string SchedTaskCat = "StreamHub - Mediathek";

    /// <summary>
    /// The prefix for channel IDs of channels provided by the Mediathek module.
    /// </summary>
    public const string ChannelIdPrefix = "StreamHub-Mediathek-";

    /// <summary>
    /// Generates a scheduled task key with the StreamHub Mediathek prefix.
    /// </summary>
    public static string GetSchedTaskKey(string key)
    {
        return $"StreamHub-Mediathek-{key}";
    }
}
