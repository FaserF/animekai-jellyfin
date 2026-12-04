using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.AnimeKai.Services;

/// <summary>
/// Maps multi-season Consumet entries, cours, and Slime specials into canonical series folders and season/episode numbers.
/// </summary>
internal static class AnimeSeasonMapper
{
    private static readonly Regex SpecialEpisodeRegex = new(@"S00E(\d{1,3})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static (string CanonicalTitle, int SeasonNumber, int EpisodeOffset) ResolveCanonicalSeriesAndSeason(string showTitle, string showSlug)
    {
        var combined = $"{showTitle} {showSlug}";
        if (combined.Contains("santa claus", StringComparison.OrdinalIgnoreCase) &&
            combined.Contains("rascal", StringComparison.OrdinalIgnoreCase))
        {
            return ("Rascal does not dream of bunny girl senpai", 2, 0);
        }

        if (combined.Contains("mushoku", StringComparison.OrdinalIgnoreCase))
        {
            if (combined.Contains("season 2 part 2", StringComparison.OrdinalIgnoreCase) || combined.Contains("season-2-part-2", StringComparison.OrdinalIgnoreCase))
            {
                return ("Mushoku tensei jobless reincarnation", 2, 12);
            }

            if (combined.Contains("season 2", StringComparison.OrdinalIgnoreCase) || combined.Contains("season-2", StringComparison.OrdinalIgnoreCase))
            {
                return ("Mushoku tensei jobless reincarnation", 2, 0);
            }

            if (combined.Contains("part 2", StringComparison.OrdinalIgnoreCase) || combined.Contains("part-2", StringComparison.OrdinalIgnoreCase))
            {
                return ("Mushoku tensei jobless reincarnation", 1, 11);
            }

            return ("Mushoku tensei jobless reincarnation", 1, 0);
        }

        if (combined.Contains("kingdom of magic", StringComparison.OrdinalIgnoreCase) || combined.Contains("kingdom-of-magic", StringComparison.OrdinalIgnoreCase))
        {
            return ("Magi the labyrinth of magic", 2, 0);
        }

        if (combined.Contains("the false faces", StringComparison.OrdinalIgnoreCase) || combined.Contains("the-false-faces", StringComparison.OrdinalIgnoreCase))
        {
            return ("Utawarerumono", 2, 0);
        }

        if (combined.Contains("mask of truth", StringComparison.OrdinalIgnoreCase) || combined.Contains("mask-of-truth", StringComparison.OrdinalIgnoreCase))
        {
            return ("Utawarerumono", 3, 0);
        }

        if (combined.Contains("fairy tail series 2", StringComparison.OrdinalIgnoreCase) || combined.Contains("fairy-tail-series-2", StringComparison.OrdinalIgnoreCase))
        {
            return ("Fairy tail", 2, 0);
        }

        if (combined.Contains("fairy tail final series", StringComparison.OrdinalIgnoreCase) || combined.Contains("fairy-tail-final-series", StringComparison.OrdinalIgnoreCase))
        {
            return ("Fairy tail", 3, 0);
        }

        var seasonMatch = Regex.Match(showTitle, @"^(?<base>.+?)(?::\s*|\s+)(?:Season\s+(?<num>\d+)|(?<num>\d+)(?:nd|rd|th)\s+Season)\s*$", RegexOptions.IgnoreCase);
        if (seasonMatch.Success && int.TryParse(seasonMatch.Groups["num"].Value, out var sNum) && sNum >= 2)
        {
            var baseTitle = seasonMatch.Groups["base"].Value.Trim();
            if (baseTitle.Contains("shield hero", StringComparison.OrdinalIgnoreCase)) baseTitle = "The rising of the shield hero";
            else if (baseTitle.Contains("golden kamuy", StringComparison.OrdinalIgnoreCase)) baseTitle = "Golden kamuy";
            else if (baseTitle.Contains("iruma", StringComparison.OrdinalIgnoreCase)) baseTitle = "Welcome to demon school iruma kun";
            else if (baseTitle.Contains("world trigger", StringComparison.OrdinalIgnoreCase)) baseTitle = "World trigger";

            return (baseTitle, sNum, 0);
        }

        if (showTitle.Trim().Equals("World Trigger 2", StringComparison.OrdinalIgnoreCase))
        {
            return ("World trigger", 2, 0);
        }

        return (showTitle, 1, 0);
    }

    internal static bool TryResolveSlimeSpecial(
        string showTitle,
        string showSlug,
        int episodeNumber,
        string episodeTitle,
        out int season0EpisodeNumber,
        out string canonicalEpTitle)
    {
        season0EpisodeNumber = 0;
        canonicalEpTitle = episodeTitle;
        var combined = $"{showTitle} {showSlug}".ToLowerInvariant();
        if (!combined.Contains("slime", StringComparison.Ordinal) ||
            combined.Contains("slime diaries", StringComparison.Ordinal))
        {
            return false;
        }

        if (combined.Contains("tales veldoras journal 2", StringComparison.Ordinal) ||
            combined.Contains("veldoras-journal-2", StringComparison.Ordinal))
        {
            season0EpisodeNumber = 8;
            canonicalEpTitle = "Tales: Veldora's Journal 2";
            return true;
        }

        if (combined.Contains("tales veldoras journal", StringComparison.Ordinal) ||
            combined.Contains("veldoras-journal", StringComparison.Ordinal))
        {
            season0EpisodeNumber = 1;
            canonicalEpTitle = "Tales: Veldora's Journal";
            return true;
        }

        if (combined.Contains("hinata sakaguchi", StringComparison.Ordinal))
        {
            season0EpisodeNumber = 7;
            canonicalEpTitle = "Digression: Hinata Sakaguchi";
            return true;
        }

        if (combined.Contains("visions of coleus", StringComparison.Ordinal))
        {
            season0EpisodeNumber = episodeNumber switch { 1 => 10, 2 => 11, _ => 12 };
            return true;
        }

        if (combined.Contains("luminous memories", StringComparison.Ordinal) ||
            combined.Contains("luminus memories", StringComparison.Ordinal))
        {
            season0EpisodeNumber = 14;
            canonicalEpTitle = "Digression: Luminus Memories";
            return true;
        }

        if (combined.Contains("season 03 specials", StringComparison.Ordinal) ||
            combined.Contains("season-03-specials", StringComparison.Ordinal))
        {
            season0EpisodeNumber = episodeNumber == 1 ? 13 : 14;
            canonicalEpTitle = episodeNumber == 1 ? "Digression: Diablo's Journal" : "Digression: Luminus Memories";
            return true;
        }

        if (combined.Contains("slime oad", StringComparison.Ordinal) ||
            combined.Contains("slime-oad", StringComparison.Ordinal))
        {
            season0EpisodeNumber = episodeNumber + 1;
            return true;
        }

        return false;
    }

    internal static string? FindExistingSlimeSeriesDir(IReadOnlyList<string> tvLibraryRoots)
    {
        foreach (var root in tvLibraryRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            var match = Directory.GetDirectories(root)
                .FirstOrDefault(d => Path.GetFileName(d).Contains("Reincarnated as a Slime", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(d).Contains("Diaries", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(d).Contains("OAD", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(d).Contains("Special", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(d).Contains("Journal", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(d).Contains("Digression", StringComparison.OrdinalIgnoreCase) &&
                                     !Path.GetFileName(d).Contains("Coleus", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(match)) return match;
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
}
