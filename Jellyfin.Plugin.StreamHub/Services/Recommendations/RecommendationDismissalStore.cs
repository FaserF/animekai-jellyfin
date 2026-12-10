using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.StreamHub.Models;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services.Recommendations;

/// <summary>
/// Thread-safe JSON store for per-user dismissed / already-seen recommendation titles.
/// </summary>
public class RecommendationDismissalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    private readonly string _filePath;
    private readonly ILogger<RecommendationDismissalStore>? _logger;
    private Dictionary<string, List<DismissedTitleEntry>> _data;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecommendationDismissalStore"/> class using Jellyfin application paths.
    /// </summary>
    public RecommendationDismissalStore(IApplicationPaths applicationPaths, ILogger<RecommendationDismissalStore> logger)
        : this(Path.Combine(applicationPaths.PluginConfigurationsPath, "animekai_recommendation_dismissals.json"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RecommendationDismissalStore"/> class with an explicit file path (for tests).
    /// </summary>
    public RecommendationDismissalStore(string filePath, ILogger<RecommendationDismissalStore>? logger = null)
    {
        _filePath = filePath;
        _logger = logger;
        _data = LoadFromDisk();
    }

    /// <summary>
    /// Returns all dismissed entries for the given user.
    /// </summary>
    public IReadOnlyList<DismissedTitleEntry> GetDismissed(Guid userId)
    {
        lock (_lock)
        {
            var key = userId.ToString("N");
            return _data.TryGetValue(key, out var list)
                ? list.OrderByDescending(x => x.DismissedAtUtc).ToList()
                : Array.Empty<DismissedTitleEntry>();
        }
    }

    /// <summary>
    /// Returns all distinct dismissed titles across all users.
    /// </summary>
    public IReadOnlyList<string> GetAllDismissedTitles()
    {
        lock (_lock)
        {
            return _data.Values
                .SelectMany(list => list)
                .Select(entry => entry.Title)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Adds or updates a dismissed title for the given user.
    /// </summary>
    public DismissedTitleEntry AddDismissal(Guid userId, string title, string reason)
    {
        var cleanTitle = (title ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle))
        {
            throw new ArgumentException("Title must not be empty.", nameof(title));
        }

        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "already_seen" : reason.Trim().ToLowerInvariant();
        var entry = new DismissedTitleEntry
        {
            Title = cleanTitle,
            Reason = normalizedReason,
            DismissedAtUtc = DateTime.UtcNow
        };

        lock (_lock)
        {
            var key = userId.ToString("N");
            if (!_data.TryGetValue(key, out var list))
            {
                list = new List<DismissedTitleEntry>();
                _data[key] = list;
            }

            list.RemoveAll(x => string.Equals(x.Title, cleanTitle, StringComparison.OrdinalIgnoreCase));
            list.Add(entry);
            SaveToDisk();
        }

        return entry;
    }

    /// <summary>
    /// Removes a dismissed title for the given user.
    /// </summary>
    public bool RemoveDismissal(Guid userId, string title)
    {
        var cleanTitle = (title ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle))
        {
            return false;
        }

        lock (_lock)
        {
            var key = userId.ToString("N");
            if (!_data.TryGetValue(key, out var list))
            {
                return false;
            }

            var removed = list.RemoveAll(x => string.Equals(x.Title, cleanTitle, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                SaveToDisk();
            }

            return removed;
        }
    }

    private Dictionary<string, List<DismissedTitleEntry>> LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new Dictionary<string, List<DismissedTitleEntry>>(StringComparer.OrdinalIgnoreCase);
            }

            var json = File.ReadAllText(_filePath);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<DismissedTitleEntry>>>(json, JsonOptions);
            return parsed ?? new Dictionary<string, List<DismissedTitleEntry>>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to load recommendation dismissals from {Path}", _filePath);
            return new Dictionary<string, List<DismissedTitleEntry>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveToDisk()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(_data, JsonOptions);
            File.WriteAllText(_filePath, json);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to save recommendation dismissals to {Path}", _filePath);
        }
    }
}
