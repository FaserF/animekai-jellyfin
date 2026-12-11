using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

public sealed record DirectMigrationEntry(
    string Title,
    string Folder,
    int? AniListId,
    string? MatchedTitle,
    string? SourceProvider,
    int FilesAffected,
    string Status,
    string Reason);

public sealed record DirectMigrationReport(
    bool DryRun,
    int ScannedConsumetFiles,
    int ConvertedFiles,
    int KeptConsumetFiles,
    IReadOnlyList<DirectMigrationEntry> Entries);

/// <summary>
/// Audits existing Consumet .strm files and selectively migrates only titles verified to resolve natively
/// via AniList + direct anime sources (HiAnime, AnimeGG, AnimeHeaven). Everything else stays on Consumet.
/// </summary>
public sealed class DirectStrmMigrationService(
    AniListCatalog aniList,
    SourceRegistry sourceRegistry,
    ILogger<DirectStrmMigrationService> logger)
{
    private static readonly Regex SeasonEpisodeRx = new(@"S(?<season>\d{1,3})E(?<ep>\d{1,4}(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EpisodeOnlyRx = new(@"\bE(?<ep>\d{1,4}(?:\.\d+)?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex YearSuffixRx = new(@"\s*\((?<year>\d{4})\)\s*$", RegexOptions.Compiled);
    private static readonly Regex SeasonDirRx = new(@"^Season\s+(?<num>\d{1,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<DirectMigrationReport> MigrateConsumetToDirectAsync(
        PluginConfiguration config,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var storageRoot = !string.IsNullOrWhiteSpace(config.DedicatedStoragePath) ? config.DedicatedStoragePath : "/data/animekai";
        var tvRoot = AnimeStorageLinker.ResolveTvStorageRoot(storageRoot);
        var moviesRoot = AnimeStorageLinker.ResolveMoviesStorageRoot(storageRoot);

        var entries = new List<DirectMigrationEntry>();
        var scanned = 0;
        var converted = 0;
        var kept = 0;

        if (Directory.Exists(tvRoot))
        {
            foreach (var showDir in Directory.EnumerateDirectories(tvRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var showName = Path.GetFileName(showDir);
                var seasonDirs = Directory.EnumerateDirectories(showDir)
                    .Where(d => SeasonDirRx.IsMatch(Path.GetFileName(d)))
                    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var targetFolders = seasonDirs.Count > 0 ? seasonDirs : [showDir];
                foreach (var folder in targetFolders)
                {
                    var folderName = Path.GetFileName(folder);
                    var seasonMatch = SeasonDirRx.Match(folderName);
                    var seasonNum = seasonMatch.Success ? int.Parse(seasonMatch.Groups["num"].Value, CultureInfo.InvariantCulture) : 1;
                    if (seasonNum == 0)
                    {
                        continue; // Keep Season 00 specials untouched
                    }

                    var queryTitle = seasonNum > 1 ? $"{StripYear(showName)} Season {seasonNum}" : StripYear(showName);
                    var result = await ProcessFolderAsync(
                        showName,
                        folder,
                        queryTitle,
                        isMovie: false,
                        config,
                        dryRun,
                        cancellationToken).ConfigureAwait(false);
                    if (result is null)
                    {
                        continue;
                    }

                    scanned += result.FilesAffected;
                    if (result.Status is "Converted" or "Eligible")
                    {
                        converted += result.FilesAffected;
                    }
                    else
                    {
                        kept += result.FilesAffected;
                    }

                    entries.Add(result);
                }
            }
        }

        if (Directory.Exists(moviesRoot))
        {
            foreach (var movieDir in Directory.EnumerateDirectories(moviesRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var movieName = Path.GetFileName(movieDir);
                var result = await ProcessFolderAsync(
                    movieName,
                    movieDir,
                    StripYear(movieName),
                    isMovie: true,
                    config,
                    dryRun,
                    cancellationToken).ConfigureAwait(false);
                if (result is null)
                {
                    continue;
                }

                scanned += result.FilesAffected;
                if (result.Status is "Converted" or "Eligible")
                {
                    converted += result.FilesAffected;
                }
                else
                {
                    kept += result.FilesAffected;
                }

                entries.Add(result);
            }
        }

        return new DirectMigrationReport(dryRun, scanned, converted, kept, entries);
    }

    private async Task<DirectMigrationEntry?> ProcessFolderAsync(
        string displayTitle,
        string folder,
        string queryTitle,
        bool isMovie,
        PluginConfiguration config,
        bool dryRun,
        CancellationToken ct)
    {
        var consumetFiles = Directory.EnumerateFiles(folder, "*.strm", SearchOption.TopDirectoryOnly)
            .Where(f => !f.EndsWith("-trailer.strm", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path: f, Url: File.ReadAllText(f).Trim()))
            .Where(x => IsConsumetStrmUrl(x.Url))
            .ToList();

        if (consumetFiles.Count == 0)
        {
            return null;
        }

        var parsedFiles = new List<(string Path, string Url, decimal Ep)>();
        foreach (var file in consumetFiles)
        {
            var ep = isMovie ? 1m : ExtractEpisodeNumber(Path.GetFileNameWithoutExtension(file.Path));
            if (ep is null or <= 0)
            {
                return new DirectMigrationEntry(displayTitle, folder, null, null, null, consumetFiles.Count, "KeptConsumet", "Could not parse episode numbers cleanly.");
            }

            parsedFiles.Add((file.Path, file.Url, ep.Value));
        }

        if (!config.Streaming.EnableStreamingChannels || !SourceRegistry.AnyEnabled)
        {
            return new DirectMigrationEntry(displayTitle, folder, null, null, null, consumetFiles.Count, "KeptConsumet", "Direct anime sources are disabled.");
        }

        try
        {
            var search = await aniList.BrowseAsync("search", 1, ct, queryTitle).ConfigureAwait(false);
            var candidate = PickBestMatch(queryTitle, search.Items);
            if (candidate is null)
            {
                return new DirectMigrationEntry(displayTitle, folder, null, null, null, consumetFiles.Count, "KeptConsumet", "No confident AniList title match.");
            }

            var matches = await sourceRegistry.SearchAsync(candidate, ct).ConfigureAwait(false);
            foreach (var m in matches.Where(x => x.Titles.Count > 0))
            {
                try
                {
                    var key = SourceRegistry.Key(m.Id, m.Titles[0].Id);
                    var eps = await sourceRegistry.EpisodesAsync(key, candidate, ct).ConfigureAwait(false);
                    var available = eps.Select(e => e.Number).ToHashSet();
                    if (!parsedFiles.All(p => available.Contains(p.Ep)))
                    {
                        continue;
                    }

                    // Live verify first episode resolves to at least one playable video URL
                    var firstEp = eps.First(e => e.Number == parsedFiles[0].Ep);
                    var firstKey = SourceRegistry.Key(m.Id, firstEp.Id);
                    var playback = await sourceRegistry.ResolveWithFallbackAsync(candidate, firstEp.Number, firstKey, ct).ConfigureAwait(false);
                    if (playback.Videos.Count == 0)
                    {
                        continue;
                    }

                    if (!dryRun)
                    {
                        foreach (var pf in parsedFiles)
                        {
                            var pubOverride = ExtractBaseOrigin(pf.Url, config.PublicServerUrl);
                            var directUrl = DirectArrHelper.BuildSignedDirectAnimeUrl(config, candidate.Id, pf.Ep, pubOverride);
                            await File.WriteAllTextAsync(pf.Path, directUrl, ct).ConfigureAwait(false);
                        }
                    }

                    logger.LogInformation("DirectStrmMigration ({DryRun}): {Title} -> AniList {Id} ({Matched}) via {Source}, {Count} files",
                        dryRun ? "DryRun" : "Converted", displayTitle, candidate.Id, candidate.Title, m.Name, parsedFiles.Count);

                    return new DirectMigrationEntry(
                        displayTitle,
                        folder,
                        candidate.Id,
                        candidate.Title,
                        m.Name,
                        parsedFiles.Count,
                        dryRun ? "Eligible" : "Converted",
                        $"Verified live playback via {m.Name}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Native check failed on {Site} for {Title}", m.Name, displayTitle);
                }
            }

            return new DirectMigrationEntry(displayTitle, folder, candidate.Id, candidate.Title, null, consumetFiles.Count, "KeptConsumet", "Native sources missing full episode match or stream resolution.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "DirectStrmMigration lookup failed for {Title}", displayTitle);
            return new DirectMigrationEntry(displayTitle, folder, null, null, null, consumetFiles.Count, "KeptConsumet", ex.Message);
        }
    }

    internal static bool IsConsumetStrmUrl(string url) =>
        url.Contains("/AnimeKai/Stream/consumet/", StringComparison.OrdinalIgnoreCase)
        || url.Contains("/StreamHub/Stream/consumet/", StringComparison.OrdinalIgnoreCase);

    internal static decimal? ExtractEpisodeNumber(string filename)
    {
        var m = SeasonEpisodeRx.Match(filename);
        if (m.Success && decimal.TryParse(m.Groups["ep"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var sEp))
        {
            return sEp;
        }

        var m2 = EpisodeOnlyRx.Match(filename);
        return m2.Success && decimal.TryParse(m2.Groups["ep"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var ep)
            ? ep
            : null;
    }

    internal static string StripYear(string name) => YearSuffixRx.Replace(name, string.Empty).Trim();

    private static string? ExtractBaseOrigin(string existingUrl, string? configuredPublicUrl)
    {
        if (!string.IsNullOrWhiteSpace(configuredPublicUrl))
        {
            return configuredPublicUrl.TrimEnd('/');
        }

        return Uri.TryCreate(existingUrl, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
    }

    private static Anime? PickBestMatch(string query, IReadOnlyList<Anime> items)
    {
        static string Norm(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]+", string.Empty);
        var q = Norm(query);
        foreach (var item in items)
        {
            if (Norm(item.Title) == q || item.Aliases.Any(a => Norm(a) == q))
            {
                return item;
            }
        }

        return items.FirstOrDefault(item => Norm(item.Title).Contains(q, StringComparison.Ordinal) || q.Contains(Norm(item.Title), StringComparison.Ordinal));
    }
}
