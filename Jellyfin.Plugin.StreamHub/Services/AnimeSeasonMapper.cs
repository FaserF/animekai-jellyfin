using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Dynamically maps multi-season anime, cours, and OVAs/Specials using standard Jellyfin
/// folder conventions and AniList metadata (with Rascal Does Not Dream as the sole explicit exception).
/// </summary>
internal static class AnimeSeasonMapper
{
    private static readonly Regex SpecialEpisodeRegex = new(@"S00E(\d{1,3})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SeasonSuffixRegex = new(
        @"^(?<base>.+?)(?::\s*|\s+)(?:Season\s+(?<num>\d+)|(?<num>\d+)(?:nd|rd|th)?\s+Season|(?<word>Second|Third|Fourth|Fifth)\s+Season|Series\s+(?<num>\d+))(?:\s+\d+)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PartSuffixRegex = new(
        @"^(?<base>.+?)(?::\s*|\s+)Part\s+(?<part>\d+)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SpecialSuffixRegex = new(
        @"^(?<base>.+?)(?::\s*|\s+)(?:OVA|OAD|Specials?|Episode\s+\d+.*|Small\s+Theater.*|Ple\s+Ple\s+Pleiades.*|(?:Old\s+Neil(?:'|\s+)?s\s+)?Mysticism\s+Class.*|Staking\s+Our\s+Youths.*|Picture\s+Drama.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static (string CanonicalTitle, int SeasonNumber, int EpisodeOffset, bool IsSpecial) ResolveDynamicMapping(
        string rawTitle,
        string showSlug,
        EnrichedSeriesMeta? enriched = null,
        IReadOnlyList<string>? existingTvRoots = null)
    {
        var combined = $"{rawTitle} {showSlug}";

        // Sole explicit exception: Crunchyroll/TMDB groups Santa Claus under Bunny Girl Senpai Season 2
        if (combined.Contains("santa claus", StringComparison.OrdinalIgnoreCase) &&
            combined.Contains("rascal", StringComparison.OrdinalIgnoreCase))
        {
            return ("Rascal does not dream of bunny girl senpai", 2, 0, false);
        }

        // Season N Episode 0 (e.g. Mushoku Tensei Season 2 Episode 0: Guardian Fitz) belongs to Season N, not Season 00
        var seasonEp0Match = Regex.Match(rawTitle, @"^(?<base>.+?)(?::\s*|\s+)Season\s+(?<num>\d+)\s+Episode\s+0\b", RegexOptions.IgnoreCase);
        if (seasonEp0Match.Success && int.TryParse(seasonEp0Match.Groups["num"].Value, out var sEp0Num))
        {
            var baseTitle = MatchExistingFolderName(seasonEp0Match.Groups["base"].Value.Trim(), existingTvRoots)
                ?? seasonEp0Match.Groups["base"].Value.Trim();
            return (baseTitle, sEp0Num, 0, false);
        }

        // 1. Dynamic Special / OVA / OAD / short parent-prefixed bonus ONA detection
        var isShortParentBonus = !string.IsNullOrWhiteSpace(enriched?.ParentSeriesTitle) &&
                                 enriched.RuntimeMinutes is > 0 and <= 12 &&
                                 NormalizeTitleKey(rawTitle).StartsWith(NormalizeTitleKey(enriched.ParentSeriesTitle), StringComparison.Ordinal);
        var isSpecialFormat = string.Equals(enriched?.Format, "OVA", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(enriched?.Format, "SPECIAL", StringComparison.OrdinalIgnoreCase) ||
                              SpecialSuffixRegex.IsMatch(rawTitle) ||
                              isShortParentBonus;

        if (isSpecialFormat && !string.Equals(enriched?.Format, "MOVIE", StringComparison.OrdinalIgnoreCase))
        {
            var baseFromTitle = StripSpecialAndSeasonSuffixes(rawTitle);
            var baseTitle = !string.IsNullOrWhiteSpace(enriched?.ParentSeriesTitle)
                ? StripSpecialAndSeasonSuffixes(enriched.ParentSeriesTitle)
                : baseFromTitle;
            baseTitle = MatchExistingFolderByProviderId(enriched?.TvdbId, enriched?.TmdbId, existingTvRoots)
                ?? MatchExistingFolderName(baseTitle, existingTvRoots)
                ?? MatchExistingFolderName(baseFromTitle, existingTvRoots)
                ?? MatchExistingFolderByPrefix(baseTitle, existingTvRoots)
                ?? MatchExistingFolderByPrefix(baseFromTitle, existingTvRoots)
                ?? MatchExistingFolderByLeadingFranchise(baseFromTitle, existingTvRoots)
                ?? baseTitle;
            return (baseTitle, 0, 0, true);
        }

        // 2. Dynamic Cour / Part detection (e.g. "... Season 2 Part 2" or "... Part 2")
        var workingTitle = rawTitle.Trim();
        var epOffset = 0;
        var partMatch = PartSuffixRegex.Match(workingTitle);
        if (partMatch.Success && int.TryParse(partMatch.Groups["part"].Value, out var partNum) && partNum >= 2)
        {
            workingTitle = partMatch.Groups["base"].Value.Trim();
            epOffset = (partNum - 1) * 11;
        }

        // 2b. Trailing " 1".." 5" on sequel/season entries when base series already exists (e.g. "Konosuba ... 2", "Fatestay ... 1")
        var trailingNumMatch = Regex.Match(workingTitle, @"^(?<base>.+?)\s+(?<num>[1-5])\s*$");
        if (trailingNumMatch.Success && int.TryParse(trailingNumMatch.Groups["num"].Value, out var trailingSeason))
        {
            var baseWithoutNum = trailingNumMatch.Groups["base"].Value.Trim();
            var existingBase = MatchExistingFolderName(baseWithoutNum, existingTvRoots);
            if (!string.IsNullOrWhiteSpace(existingBase))
            {
                return (existingBase, trailingSeason, epOffset, false);
            }
        }

        // 3. Dynamic Season N / Nth Season / Second..Fifth Season / Series N detection
        var seasonMatch = SeasonSuffixRegex.Match(workingTitle);
        if (seasonMatch.Success)
        {
            var seasonNum = 0;
            if (int.TryParse(seasonMatch.Groups["num"].Value, out var parsedNum))
            {
                seasonNum = parsedNum;
            }
            else if (seasonMatch.Groups["word"].Success)
            {
                seasonNum = seasonMatch.Groups["word"].Value.ToLowerInvariant() switch
                {
                    "second" => 2,
                    "third" => 3,
                    "fourth" => 4,
                    "fifth" => 5,
                    _ => 0
                };
            }

            if (seasonNum >= 2)
            {
                var baseTitle = seasonMatch.Groups["base"].Value.Trim();
                baseTitle = MatchExistingFolderName(baseTitle, existingTvRoots) ?? baseTitle;
                return (baseTitle, seasonNum, epOffset, false);
            }
        }

        // 3b. Dynamic Roman numeral / 'R' sequel suffix (e.g. "... R", "... II", "... III")
        var sequelMatch = Regex.Match(workingTitle, @"^(?<base>.+?)(?::\s*|\s+)(?<seq>R|II|III|IV)\s*$", RegexOptions.IgnoreCase);
        if (sequelMatch.Success)
        {
            var baseCandidate = sequelMatch.Groups["base"].Value.Trim();
            var matchedBase = MatchExistingFolderName(baseCandidate, existingTvRoots) ?? baseCandidate;
            var seqNum = sequelMatch.Groups["seq"].Value.ToUpperInvariant() switch
            {
                "R" or "II" => 2,
                "III" => 3,
                "IV" => 4,
                _ => 2
            };
            return (matchedBase, seqNum, epOffset, false);
        }

        // 4. Direct match against AniList PARENT/PREQUEL TV title or AniZip TVDB/TMDB ID when title differs from Season 1
        if (enriched != null && (enriched.SequelNumber >= 2 || !string.IsNullOrWhiteSpace(enriched.ParentSeriesTitle)))
        {
            var hasExplicitSequelHint =
                Regex.IsMatch(showSlug ?? string.Empty, @"(?:season-\d+|part-\d+|\bii\b|\biii\b|\biv\b|2nd|3rd|4th)", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(rawTitle, @"(?:\b(?:ii|iii|iv|2nd|3rd|4th)\b|!!)", RegexOptions.IgnoreCase);
            if (!hasExplicitSequelHint &&
                !string.IsNullOrWhiteSpace(enriched.ParentSeriesTitle) &&
                string.Equals(NormalizeTitleKey(workingTitle), NormalizeTitleKey(enriched.ParentSeriesTitle), StringComparison.Ordinal))
            {
                var baseMatch = MatchExistingFolderName(workingTitle, existingTvRoots) ?? workingTitle;
                return (baseMatch, 1, epOffset, false);
            }

            var idMatched = MatchExistingFolderByProviderId(enriched.TvdbId, enriched.TmdbId, existingTvRoots);
            if (!string.IsNullOrWhiteSpace(idMatched))
            {
                var seqNum = enriched.SequelNumber is >= 2 ? enriched.SequelNumber.Value : 2;
                return (idMatched, seqNum, epOffset, false);
            }

            if (!string.IsNullOrWhiteSpace(enriched.ParentSeriesTitle))
            {
                var parentBase = SeasonSuffixRegex.Replace(enriched.ParentSeriesTitle, "${base}").Trim();
                parentBase = Regex.Replace(parentBase, @"\s+Cour\s+\d+\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();
                var parentMatched = MatchExistingFolderName(enriched.ParentSeriesTitle, existingTvRoots)
                    ?? MatchExistingFolderName(parentBase, existingTvRoots);
                if (!string.IsNullOrWhiteSpace(parentMatched) || enriched.SequelNumber is >= 2)
                {
                    var seqNum = enriched.SequelNumber is >= 2 ? enriched.SequelNumber.Value : 2;
                    return (parentMatched ?? parentBase, seqNum, epOffset, false);
                }
            }
        }

        var canonical = MatchExistingFolderName(workingTitle, existingTvRoots);
        if (canonical == null && enriched == null && SpecialSuffixRegex.IsMatch(workingTitle))
        {
            var prefixMatch = MatchExistingFolderByPrefix(workingTitle, existingTvRoots);
            if (!string.IsNullOrWhiteSpace(prefixMatch))
            {
                return (prefixMatch, 0, 0, true);
            }
        }

        return (canonical ?? workingTitle, 1, epOffset, false);
    }

    private static string StripSpecialAndSeasonSuffixes(string input)
    {
        var current = input.Trim().Trim('-', ':', ' ');
        for (var i = 0; i < 3; i++)
        {
            var next = SpecialSuffixRegex.Replace(current, "${base}").Trim().Trim('-', ':', ' ');
            next = SeasonSuffixRegex.Replace(next, "${base}").Trim().Trim('-', ':', ' ');
            next = Regex.Replace(next, @"\s+Cour\s+\d+\s*$", string.Empty, RegexOptions.IgnoreCase).Trim().Trim('-', ':', ' ');
            if (string.Equals(next, current, StringComparison.Ordinal))
            {
                break;
            }

            current = next;
        }

        return current;
    }

    internal static string? MatchExistingFolderByPrefix(string candidateTitle, IReadOnlyList<string>? tvRoots)
    {
        if (string.IsNullOrWhiteSpace(candidateTitle) || tvRoots == null || tvRoots.Count == 0)
        {
            return null;
        }

        var normCandidate = NormalizeTitleKey(Regex.Replace(candidateTitle, @"\s*\(\d{4}\)\s*$", string.Empty));
        string? bestMatch = null;
        var bestLen = 0;
        foreach (var root in tvRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var dirName = Path.GetFileName(dir);
                var normDir = NormalizeTitleKey(Regex.Replace(dirName, @"\s*\(\d{4}\)\s*$", string.Empty));
                if (normDir.Length >= 5 && normCandidate.StartsWith(normDir, StringComparison.Ordinal) && normDir.Length > bestLen)
                {
                    bestMatch = dirName;
                    bestLen = normDir.Length;
                }
            }
        }

        return bestMatch;
    }

    internal static string? MatchExistingFolderByLeadingFranchise(string candidateTitle, IReadOnlyList<string>? tvRoots)
    {
        if (string.IsNullOrWhiteSpace(candidateTitle) || tvRoots == null || tvRoots.Count == 0)
        {
            return null;
        }

        var firstToken = Regex.Match(candidateTitle.Trim(), @"^[A-Za-z0-9]{6,}").Value.ToLowerInvariant();
        if (string.IsNullOrEmpty(firstToken))
        {
            return null;
        }

        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in tvRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var dirName = Path.GetFileName(dir);
                var dirFirst = Regex.Match(dirName.Trim(), @"^[A-Za-z0-9]{6,}").Value.ToLowerInvariant();
                if (string.Equals(dirFirst, firstToken, StringComparison.Ordinal))
                {
                    matches.Add(dirName);
                }
            }
        }

        return matches.Count == 1 ? matches.First() : null;
    }

    internal static string? MatchExistingFolderByProviderId(string? tvdbId, string? tmdbId, IReadOnlyList<string>? tvRoots)
    {
        if ((string.IsNullOrWhiteSpace(tvdbId) && string.IsNullOrWhiteSpace(tmdbId)) || tvRoots == null || tvRoots.Count == 0)
        {
            return null;
        }

        foreach (var root in tvRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var nfo = Path.Combine(dir, "tvshow.nfo");
                if (!File.Exists(nfo)) continue;
                try
                {
                    var txt = File.ReadAllText(nfo);
                    if ((!string.IsNullOrWhiteSpace(tvdbId) &&
                         (txt.Contains($">{tvdbId}</tvdbid>", StringComparison.OrdinalIgnoreCase) ||
                          txt.Contains($"type=\"tvdb\">{tvdbId}</uniqueid>", StringComparison.OrdinalIgnoreCase) ||
                          txt.Contains($"type=\"tvdb\" default=\"false\">{tvdbId}</uniqueid>", StringComparison.OrdinalIgnoreCase) ||
                          txt.Contains($"type=\"tvdb\" default=\"true\">{tvdbId}</uniqueid>", StringComparison.OrdinalIgnoreCase))) ||
                        (!string.IsNullOrWhiteSpace(tmdbId) &&
                         (txt.Contains($">{tmdbId}</tmdbid>", StringComparison.OrdinalIgnoreCase) ||
                          txt.Contains($"type=\"tmdb\">{tmdbId}</uniqueid>", StringComparison.OrdinalIgnoreCase) ||
                          txt.Contains($"type=\"tmdb\" default=\"false\">{tmdbId}</uniqueid>", StringComparison.OrdinalIgnoreCase) ||
                          txt.Contains($"type=\"tmdb\" default=\"true\">{tmdbId}</uniqueid>", StringComparison.OrdinalIgnoreCase))))
                    {
                        return Path.GetFileName(dir);
                    }
                }
                catch (IOException)
                {
                    // Skip unreadable NFO
                }
            }
        }

        return null;
    }

    internal static (string CanonicalTitle, int SeasonNumber, int EpisodeOffset) ResolveCanonicalSeriesAndSeason(string showTitle, string showSlug)
    {
        var (title, season, offset, _) = ResolveDynamicMapping(showTitle, showSlug);
        return (title, season, offset);
    }

    internal static string? MatchExistingFolderName(string candidateTitle, IReadOnlyList<string>? tvRoots)
    {
        if (string.IsNullOrWhiteSpace(candidateTitle) || tvRoots == null || tvRoots.Count == 0)
        {
            return null;
        }

        var normCandidate = NormalizeTitleKey(Regex.Replace(candidateTitle, @"\s*\(\d{4}\)\s*$", string.Empty));
        foreach (var root in tvRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var dirName = Path.GetFileName(dir);
                var normDir = NormalizeTitleKey(Regex.Replace(dirName, @"\s*\(\d{4}\)\s*$", string.Empty));
                if (string.Equals(normDir, normCandidate, StringComparison.Ordinal))
                {
                    return dirName;
                }
            }
        }

        return null;
    }

    internal static string? FindExistingSeriesDir(string baseTitle, IReadOnlyList<string> tvLibraryRoots)
    {
        var normCandidate = NormalizeTitleKey(Regex.Replace(baseTitle, @"\s*\(\d{4}\)\s*$", string.Empty));
        foreach (var root in tvLibraryRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var dirName = Path.GetFileName(dir);
                var normDir = NormalizeTitleKey(Regex.Replace(dirName, @"\s*\(\d{4}\)\s*$", string.Empty));
                if (string.Equals(normDir, normCandidate, StringComparison.Ordinal) ||
                    normDir.StartsWith(normCandidate, StringComparison.Ordinal))
                {
                    return dir;
                }
            }
        }

        return null;
    }

    internal static HashSet<int> GetExistingSpecialEpisodeNumbers(string seriesDir)
    {
        var existing = new HashSet<int>();
        foreach (var sub in new[] { "Season 00", "Specials" })
        {
            var dir = Path.Combine(seriesDir, sub);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir))
            {
                var ext = Path.GetExtension(file);
                if (!ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".avi", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".strm", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var m = SpecialEpisodeRegex.Match(Path.GetFileName(file));
                if (m.Success && int.TryParse(m.Groups[1].Value, out var epNum))
                {
                    existing.Add(epNum);
                }
            }
        }

        return existing;
    }

    private static string NormalizeTitleKey(string s) =>
        Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]", string.Empty);
}
