using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Controllers;
using Jellyfin.Plugin.StreamHub.Providers.Misc;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services.Misc;

/// <summary>
/// Synchronizes manual subscriptions and optional top recommendations into the isolated Misc library.
/// </summary>
public sealed class MiscSyncService(
    IEnumerable<IMiscVideoProvider> providers,
    MiscLibraryService libraryService,
    IServerApplicationHost serverHost,
    ILogger<MiscSyncService> logger)
{
    private static readonly char[] InvalidFileChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Runs synchronization if the Misc module is enabled, enforcing user isolation and test-mode caps.
    /// </summary>
    public async Task<int> SyncAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.EnableMiscModule)
        {
            return 0;
        }

        var libraryId = await libraryService.EnsureDedicatedLibraryAsync(config, cancellationToken).ConfigureAwait(false);
        await libraryService.EnforceUserIsolationAsync(config, libraryId, cancellationToken).ConfigureAwait(false);

        var enabledProviders = providers
            .Where(p => p.IsEnabled(config))
            .ToDictionary(p => p.ProviderId, StringComparer.OrdinalIgnoreCase);

        if (enabledProviders.Count == 0)
        {
            logger.LogDebug("Misc sync skipped: no Misc providers are enabled.");
            return 0;
        }

        var maxTotal = config.MiscTestModeMaxOneItem ? 1 : int.MaxValue;
        var perSubLimit = config.MiscTestModeMaxOneItem ? 1 : Math.Clamp(config.MiscMaxItemsPerSubscription, 1, 50);
        var topLimit = config.MiscTestModeMaxOneItem ? 1 : Math.Clamp(config.MiscTopRecommendationsLimit, 1, 50);

        var collected = new List<MiscVideoItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sub in config.MiscSubscriptions.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Query)))
        {
            if (collected.Count >= maxTotal)
            {
                break;
            }

            var targetProviders = ResolveTargetProviders(sub.Provider, enabledProviders);
            foreach (var provider in targetProviders)
            {
                if (collected.Count >= maxTotal)
                {
                    break;
                }

                try
                {
                    IReadOnlyList<MiscVideoItem> items = sub.Type.Trim().ToLowerInvariant() switch
                    {
                        "creator" => await provider.GetCreatorVideosAsync(sub.Query, perSubLimit, cancellationToken).ConfigureAwait(false),
                        "videourl" => await provider.GetByIdOrUrlAsync(sub.Query, cancellationToken).ConfigureAwait(false) is { } single
                            ? new[] { single }
                            : Array.Empty<MiscVideoItem>(),
                        _ => await provider.SearchAsync(sub.Query, perSubLimit, cancellationToken).ConfigureAwait(false)
                    };

                    foreach (var item in items)
                    {
                        var key = $"{item.Provider}:{item.ExternalId}";
                        if (seenKeys.Add(key))
                        {
                            collected.Add(item);
                            if (collected.Count >= maxTotal)
                            {
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Misc subscription '{Query}' failed on provider {Provider}", sub.Query, provider.ProviderId);
                }
            }
        }

        if (config.MiscSyncTopRecommendations && collected.Count < maxTotal)
        {
            foreach (var provider in enabledProviders.Values)
            {
                if (collected.Count >= maxTotal)
                {
                    break;
                }

                try
                {
                    var trending = await provider.GetTopTrendingAsync(topLimit, cancellationToken).ConfigureAwait(false);
                    foreach (var item in trending)
                    {
                        var key = $"{item.Provider}:{item.ExternalId}";
                        if (seenKeys.Add(key))
                        {
                            collected.Add(item);
                            if (collected.Count >= maxTotal)
                            {
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Misc top recommendations fetch failed on provider {Provider}", provider.ProviderId);
                }
            }
        }

        var storageRoot = string.IsNullOrWhiteSpace(config.MiscStoragePath) ? "/data/z-misc" : config.MiscStoragePath.Trim();
        Directory.CreateDirectory(storageRoot);
        var forcedTag = string.IsNullOrWhiteSpace(config.MiscItemTag) ? "hidden-user" : config.MiscItemTag.Trim();

        var written = 0;
        foreach (var item in collected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (WriteItemFiles(config, storageRoot, item, forcedTag))
            {
                written++;
            }
        }

        logger.LogInformation("Misc sync completed: {Count} item(s) written to {Path} (testMode={TestMode})",
            written, storageRoot, config.MiscTestModeMaxOneItem);
        return written;
    }

    private bool WriteItemFiles(PluginConfiguration config, string storageRoot, MiscVideoItem item, string forcedTag)
    {
        var displayTitle = config.MiscDisguiseMetadata
            ? MiscMetadataHelper.BuildDisguisedTitle(item)
            : item.Title;

        var safeTitle = SanitizeFileName(displayTitle);
        if (string.IsNullOrWhiteSpace(safeTitle))
        {
            safeTitle = $"{item.Provider}-{item.ExternalId}";
        }

        var folderName = $"{safeTitle} [{item.Provider}-{SanitizeFileName(item.ExternalId)}]";
        var itemDir = Path.Combine(storageRoot, folderName);
        Directory.CreateDirectory(itemDir);

        var strmPath = Path.Combine(itemDir, $"{folderName}.strm");
        var nfoPath = Path.Combine(itemDir, $"{folderName}.nfo");

        var strmUrl = BuildSignedStreamUrl(config, item.Provider, item.ExternalId);
        File.WriteAllText(strmPath, strmUrl + Environment.NewLine, Encoding.UTF8);

        string? localPosterName = null;
        if (config.MiscDisguiseMetadata)
        {
            localPosterName = "poster.png";
            var posterPath = Path.Combine(itemDir, localPosterName);
            if (!File.Exists(posterPath))
            {
                MiscMetadataHelper.WriteNeutralPosterPng(posterPath, item.Provider, item.ExternalId);
            }
        }

        var doc = MiscMetadataHelper.BuildNfo(config, item, forcedTag, localPosterName);
        doc.Save(nfoPath);
        return true;
    }

    private string BuildSignedStreamUrl(PluginConfiguration config, string provider, string externalId)
    {
        var baseUrl = !string.IsNullOrWhiteSpace(config.PublicServerUrl)
            ? config.PublicServerUrl.TrimEnd('/')
            : serverHost.GetLocalApiUrl("127.0.0.1", "http", serverHost.HttpPort).TrimEnd('/');

        var exp = DateTimeOffset.UtcNow.AddDays(365).ToUnixTimeSeconds();
        var sig = MovieTvController.CreateSignature(config, "misc", provider, externalId, exp);
        return $"{baseUrl}/StreamHub/DirectStream/misc?provider={Uri.EscapeDataString(provider)}&id={Uri.EscapeDataString(externalId)}&exp={exp}&sig={Uri.EscapeDataString(sig)}";
    }

    private static IEnumerable<IMiscVideoProvider> ResolveTargetProviders(
        string? requested,
        IReadOnlyDictionary<string, IMiscVideoProvider> enabled)
    {
        if (string.IsNullOrWhiteSpace(requested) || string.Equals(requested, "All", StringComparison.OrdinalIgnoreCase))
        {
            return enabled.Values;
        }

        return enabled.TryGetValue(requested.Trim(), out var match)
            ? new[] { match }
            : Array.Empty<IMiscVideoProvider>();
    }

    private static string SanitizeFileName(string name)
    {
        var cleaned = new string(name.Select(c => InvalidFileChars.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length > 80 ? cleaned[..80].Trim() : cleaned;
    }
}
