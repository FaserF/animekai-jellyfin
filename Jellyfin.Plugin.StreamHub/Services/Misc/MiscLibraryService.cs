using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services.Misc;

/// <summary>
/// Manages the mandatory dedicated Jellyfin library and strict per-user visibility isolation
/// (EnabledFolders + BlockedTags) for the optional Misc module.
/// </summary>
public sealed class MiscLibraryService(
    ILibraryManager libraryManager,
    IUserManager userManager,
    ILogger<MiscLibraryService> logger)
{
    /// <summary>
    /// Ensures the dedicated storage directory and Jellyfin virtual library exist.
    /// </summary>
    public async Task<string?> EnsureDedicatedLibraryAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var libraryName = string.IsNullOrWhiteSpace(config.MiscLibraryName) ? "Z-Misc" : config.MiscLibraryName.Trim();
        var storagePath = string.IsNullOrWhiteSpace(config.MiscStoragePath) ? "/data/z-misc" : config.MiscStoragePath.Trim();

        Directory.CreateDirectory(storagePath);
        var normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storagePath));

        var folders = libraryManager.GetVirtualFolders() ?? new List<VirtualFolderInfo>();
        var existing = folders.FirstOrDefault(v =>
            string.Equals(v.Name, libraryName, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            var options = new LibraryOptions
            {
                PathInfos = new[] { new MediaPathInfo(normalizedTarget) },
                EnablePhotos = false,
                EnableRealtimeMonitor = false,
                SaveLocalMetadata = true
            };

            await libraryManager.AddVirtualFolder(libraryName, CollectionTypeOptions.movies, options, refreshLibrary: false)
                .ConfigureAwait(false);

            logger.LogInformation("Created isolated Misc library '{Library}' at {Path}", libraryName, normalizedTarget);
            folders = libraryManager.GetVirtualFolders() ?? new List<VirtualFolderInfo>();
            existing = folders.FirstOrDefault(v =>
                string.Equals(v.Name, libraryName, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            var locations = existing.Locations ?? Array.Empty<string>();
            var hasPath = locations.Any(loc =>
                !string.IsNullOrWhiteSpace(loc) &&
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(loc)), normalizedTarget, StringComparison.OrdinalIgnoreCase));

            if (!hasPath)
            {
                libraryManager.AddMediaPath(existing.Name, new MediaPathInfo(normalizedTarget));
                logger.LogInformation("Added storage path {Path} to Misc library '{Library}'", normalizedTarget, existing.Name);
            }
        }

        return existing?.ItemId;
    }

    /// <summary>
    /// Enforces that ONLY whitelisted users can access the dedicated library and items with the configured tag.
    /// All other users have the library removed from EnabledFolders and the tag added to BlockedTags.
    /// </summary>
    public async Task EnforceUserIsolationAsync(PluginConfiguration config, string? libraryItemId, CancellationToken cancellationToken)
    {
        var libraryName = string.IsNullOrWhiteSpace(config.MiscLibraryName) ? "Z-Misc" : config.MiscLibraryName.Trim();
        var tag = string.IsNullOrWhiteSpace(config.MiscItemTag) ? "hidden-user" : config.MiscItemTag.Trim();

        var folders = libraryManager.GetVirtualFolders() ?? new List<VirtualFolderInfo>();
        libraryItemId ??= folders.FirstOrDefault(v => string.Equals(v.Name, libraryName, StringComparison.OrdinalIgnoreCase))?.ItemId;

        var otherFolderIds = folders
            .Where(v => !string.Equals(v.Name, libraryName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v.ItemId))
            .Select(v => v.ItemId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var allowedUsers = ParseAllowedUsernames(config.MiscAllowedUsernames);

        foreach (var user in userManager.GetUsers().ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isAllowed = allowedUsers.Contains(user.Username);
            var changed = false;

            if (!isAllowed)
            {
                if (user.HasPermission(PermissionKind.EnableAllFolders))
                {
                    user.SetPermission(PermissionKind.EnableAllFolders, false);
                    user.SetPreference(PreferenceKind.EnabledFolders, otherFolderIds);
                    changed = true;
                }
                else if (!string.IsNullOrWhiteSpace(libraryItemId))
                {
                    var currentEnabled = user.GetPreference(PreferenceKind.EnabledFolders) ?? Array.Empty<string>();
                    if (currentEnabled.Contains(libraryItemId, StringComparer.OrdinalIgnoreCase))
                    {
                        var filtered = currentEnabled
                            .Where(id => !string.Equals(id, libraryItemId, StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                        user.SetPreference(PreferenceKind.EnabledFolders, filtered);
                        changed = true;
                    }
                }

                var blockedTags = user.GetPreference(PreferenceKind.BlockedTags) ?? Array.Empty<string>();
                if (!blockedTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                {
                    user.SetPreference(PreferenceKind.BlockedTags, blockedTags.Concat(new[] { tag }).ToArray());
                    changed = true;
                }
            }
            else
            {
                var blockedTags = user.GetPreference(PreferenceKind.BlockedTags) ?? Array.Empty<string>();
                if (blockedTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                {
                    user.SetPreference(
                        PreferenceKind.BlockedTags,
                        blockedTags.Where(t => !string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)).ToArray());
                    changed = true;
                }

                if (!user.HasPermission(PermissionKind.EnableAllFolders) && !string.IsNullOrWhiteSpace(libraryItemId))
                {
                    var currentEnabled = user.GetPreference(PreferenceKind.EnabledFolders) ?? Array.Empty<string>();
                    if (!currentEnabled.Contains(libraryItemId, StringComparer.OrdinalIgnoreCase))
                    {
                        user.SetPreference(PreferenceKind.EnabledFolders, currentEnabled.Concat(new[] { libraryItemId }).ToArray());
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                await userManager.UpdateUserAsync(user).ConfigureAwait(false);
                logger.LogInformation("Updated Misc visibility isolation for user '{Username}' (allowed={Allowed})", user.Username, isAllowed);
            }
        }
    }

    internal static HashSet<string> ParseAllowedUsernames(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return raw
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
