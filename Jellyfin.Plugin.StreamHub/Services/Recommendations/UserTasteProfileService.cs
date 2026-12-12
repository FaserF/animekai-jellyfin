using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services.Recommendations;

/// <summary>
/// Extracted taste profile for a single Jellyfin user across selected libraries.
/// </summary>
public sealed class UserTasteProfile
{
    /// <summary>Gets or sets the Jellyfin user ID.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the Jellyfin username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets the names of libraries analyzed.</summary>
    public List<string> AnalyzedLibraries { get; set; } = new();

    /// <summary>Gets or sets completed, favorited, or rewatched hits.</summary>
    public List<string> CompletedHits { get; set; } = new();

    /// <summary>Gets or sets titles started and dropped early.</summary>
    public List<string> DroppedEarly { get; set; } = new();

    /// <summary>Gets or sets all titles already owned or watched across Jellyfin, Emby, and AnimeKai.</summary>
    public List<string> AllOwnedTitles { get; set; } = new();

    /// <summary>Gets or sets top watched/favorited TMDb seed items for Similar discovery.</summary>
    public List<(int TmdbId, string MediaType, string Title)> SeedTmdbItems { get; set; } = new();
}

/// <summary>
/// Builds a structured user taste profile from Jellyfin's in-process library and user data managers.
/// </summary>
public class UserTasteProfileService
{
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<UserTasteProfileService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserTasteProfileService"/> class.
    /// </summary>
    public UserTasteProfileService(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        ILogger<UserTasteProfileService> logger)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// Returns all Jellyfin users along with their visible libraries and default selection flags.
    /// </summary>
    public List<RecommendationUserInfo> GetUsersWithLibraries(PluginConfiguration config)
    {
        var result = new List<RecommendationUserInfo>();
        foreach (var user in _userManager.GetUsers().OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase))
        {
            var libraries = GetUserLibraries(user, config);
            result.Add(new RecommendationUserInfo
            {
                Id = user.Id,
                Name = user.Username,
                Libraries = libraries
            });
        }

        return result;
    }

    /// <summary>
    /// Extracts completed hits, early drops, and owned titles for a user across selected libraries.
    /// </summary>
    public UserTasteProfile BuildProfile(Guid userId, IReadOnlyCollection<Guid>? requestedLibraryIds, PluginConfiguration config)
    {
        var user = _userManager.GetUserById(userId)
            ?? throw new KeyNotFoundException($"Jellyfin user {userId} not found.");

        var availableLibraries = GetUserLibraries(user, config);
        List<RecommendationLibraryInfo> selectedLibraries;
        if (requestedLibraryIds != null && requestedLibraryIds.Count > 0)
        {
            var idSet = new HashSet<Guid>(requestedLibraryIds);
            selectedLibraries = availableLibraries.Where(l => idSet.Contains(l.Id)).ToList();
        }
        else
        {
            selectedLibraries = availableLibraries.Where(l => l.SelectedByDefault).ToList();
        }

        var profile = new UserTasteProfile
        {
            UserId = user.Id,
            Username = user.Username,
            AnalyzedLibraries = selectedLibraries.Select(l => l.Name).ToList()
        };

        var hits = new List<(int Score, string Label, int? TmdbId, string MediaType, string RawTitle)>();
        var drops = new List<string>();
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var lib in selectedLibraries)
        {
            var query = new InternalItemsQuery(user)
            {
                ParentId = lib.Id,
                IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Movie },
                Recursive = true
            };

            var items = _libraryManager.GetItemList(query);
            var miscTag = Plugin.Instance?.Configuration?.MiscItemTag ?? "hidden-user";
            var miscPath = Plugin.Instance?.Configuration?.MiscStoragePath ?? "/data/z-misc";
            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Name) ||
                    (!string.IsNullOrWhiteSpace(item.Path) && item.Path.Contains(miscPath, StringComparison.OrdinalIgnoreCase)) ||
                    (item.Tags ?? Array.Empty<string>()).Any(t => string.Equals(t, miscTag, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                owned.Add(item.Name.Trim());
                var userData = _userDataManager.GetUserData(user, item);
                if (userData == null)
                {
                    continue;
                }

                var label = item.ProductionYear.HasValue
                    ? $"{item.Name} ({item.ProductionYear.Value})"
                    : item.Name;

                int? tmdbId = item.ProviderIds != null && item.ProviderIds.TryGetValue("Tmdb", out var tmdbStr) && int.TryParse(tmdbStr, out var parsedTmdb)
                    ? parsedTmdb
                    : null;
                var itemMediaType = item.GetBaseItemKind() == BaseItemKind.Movie ? "movie" : "tv";

                if (userData.IsFavorite || userData.Played || userData.PlayCount > 0)
                {
                    var score = (userData.IsFavorite ? 100 : 0) + (userData.PlayCount * 10) + (userData.Played ? 20 : 0);
                    hits.Add((score, userData.PlayCount > 1 ? $"{label} [x{userData.PlayCount}]" : label, tmdbId, itemMediaType, item.Name.Trim()));
                }
                else if (userData.PlaybackPositionTicks > 0)
                {
                    drops.Add(label);
                }
            }
        }

        // Also scan deduplication libraries (e.g. Emby, AnimeKai) so already-watched or owned titles are never re-recommended
        var dedupPatterns = SplitCsv(config.RecommendationDedupLibraries);
        if (dedupPatterns.Count > 0)
        {
            var selectedIds = new HashSet<Guid>(selectedLibraries.Select(l => l.Id));
            foreach (var lib in availableLibraries.Where(l => !selectedIds.Contains(l.Id) && dedupPatterns.Any(p => l.Name.Contains(p, StringComparison.OrdinalIgnoreCase))))
            {
                var dedupQuery = new InternalItemsQuery(user)
                {
                    ParentId = lib.Id,
                    IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Movie },
                    Recursive = true
                };

                foreach (var item in _libraryManager.GetItemList(dedupQuery))
                {
                    if (string.IsNullOrWhiteSpace(item.Name))
                    {
                        continue;
                    }

                    owned.Add(item.Name.Trim());
                    var userData = _userDataManager.GetUserData(user, item);
                    if (userData != null && (userData.IsFavorite || userData.Played || userData.PlayCount > 0))
                    {
                        var label = item.ProductionYear.HasValue ? $"{item.Name} ({item.ProductionYear.Value})" : item.Name;
                        int? tmdbId = item.ProviderIds != null && item.ProviderIds.TryGetValue("Tmdb", out var tmdbStr) && int.TryParse(tmdbStr, out var parsedTmdb)
                            ? parsedTmdb
                            : null;
                        var itemMediaType = item.GetBaseItemKind() == BaseItemKind.Movie ? "movie" : "tv";
                        var score = (userData.IsFavorite ? 90 : 0) + (userData.PlayCount * 10) + (userData.Played ? 15 : 0);
                        hits.Add((score, label, tmdbId, itemMediaType, item.Name.Trim()));
                    }
                }
            }
        }

        profile.CompletedHits = hits
            .OrderByDescending(x => x.Score)
            .Select(x => x.Label)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToList();

        profile.SeedTmdbItems = hits
            .Where(x => x.TmdbId.HasValue)
            .OrderByDescending(x => x.Score)
            .Select(x => (x.TmdbId!.Value, x.MediaType, x.RawTitle))
            .DistinctBy(x => (x.Value, x.MediaType))
            .Take(10)
            .ToList();

        profile.DroppedEarly = drops
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(30)
            .ToList();

        profile.AllOwnedTitles = owned
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _logger.LogInformation(
            "Built taste profile for {User}: {Libs} libraries, {Hits} hits, {Drops} drops, {Owned} owned",
            profile.Username,
            profile.AnalyzedLibraries.Count,
            profile.CompletedHits.Count,
            profile.DroppedEarly.Count,
            profile.AllOwnedTitles.Count);

        return profile;
    }

    private List<RecommendationLibraryInfo> GetUserLibraries(Jellyfin.Database.Implementations.Entities.User user, PluginConfiguration config)
    {
        var folders = _libraryManager.GetUserRootFolder().GetChildren(user, true);
        var includes = SplitCsv(config.RecommendationIncludedLibraries);
        var excludes = SplitCsv(config.RecommendationExcludedLibraries);

        var result = new List<RecommendationLibraryInfo>();
        foreach (var folder in folders.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(folder.Name))
            {
                continue;
            }

            bool selected;
            if (includes.Count > 0)
            {
                selected = includes.Any(inc => folder.Name.Contains(inc, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                selected = !excludes.Any(exc => folder.Name.Contains(exc, StringComparison.OrdinalIgnoreCase));
            }

            result.Add(new RecommendationLibraryInfo
            {
                Id = folder.Id,
                Name = folder.Name,
                SelectedByDefault = selected
            });
        }

        return result;
    }

    private static List<string> SplitCsv(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? new List<string>()
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
