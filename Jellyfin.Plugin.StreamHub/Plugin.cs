using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.StreamHub;

/// <summary>
/// Main plugin instance for Anime Kai &amp; Fan-Edits universal integration.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="xmlSerializer">The XML serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// Gets or sets an optional initialization error message (used by Mediathek DB migration checks).
    /// </summary>
    public string? InitializationExceptionMessage { get; set; }

    /// <summary>
    /// Gets or sets an optional initialization exception (used by Mediathek DB migration checks).
    /// </summary>
    public Exception? InitializationException { get; set; }

    /// <summary>
    /// Event raised when plugin configuration is saved.
    /// </summary>
    public static event EventHandler? ConfigurationSaved;

    /// <summary>
    /// Raises the <see cref="ConfigurationSaved"/> event.
    /// </summary>
    public static void RaiseConfigurationSaved()
    {
        ConfigurationSaved?.Invoke(Instance, EventArgs.Empty);
    }

    /// <inheritdoc />
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        base.UpdateConfiguration(configuration);
        RaiseConfigurationSaved();

        if (configuration is PluginConfiguration cfg &&
            (!cfg.Mediathek.EnableMediathek || !cfg.Mediathek.VirtualLibrary.EnableVirtualLibrary))
        {
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    Providers.Mediathek.Services.Library.VirtualLibraryCleaner.CleanupDisabledVirtualLibrary(
                        cfg.Mediathek,
                        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                        System.Threading.CancellationToken.None);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning("StreamHub virtual library cleanup on config save failed: {0}", ex.Message);
                }
            });
        }
    }

    /// <inheritdoc />
    public override string Name => "StreamHub";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("aaf63d7c-95e2-4cda-a6fc-7fbea2b90f8a");

    /// <inheritdoc />
    public override string Description =>
        "Universal multi-platform streaming & download hub for Jellyfin: AnimeKai (Re:Zero Perfect Run, One Pace, Naruto Kai, Bleach Kai, Consumet), Live-Action Movies/TV & CloudStream, and Mediathek (ARD, ZDF, ORF, SRF, KiKA, ARTE, 3sat).";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html"
            },
            new PluginPageInfo
            {
                Name = "StreamHub Request Portal",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.animeRequestPage.html"
            }
        };
    }
}
