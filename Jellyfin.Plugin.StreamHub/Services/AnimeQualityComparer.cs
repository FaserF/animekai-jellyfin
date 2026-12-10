using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.StreamHub.Models;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Pure helper for detecting anime titles, extracting local video/audio quality &amp; language profiles,
/// and comparing them against AnimeKai HLS (.strm) capabilities.
/// </summary>
public static class AnimeQualityComparer
{
    private static readonly Regex Res4KRegex = new(@"\b(2160p|4k|uhd)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Res1080Regex = new(@"\b1080[pi]\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Res720Regex = new(@"\b720p\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Res480Regex = new(@"\b480p\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RemuxRegex = new(@"\bremux\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LosslessAudioRegex = new(@"\b(dts-?hd|truehd|flac|lpcm|pcm)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GermanTagRegex = new(@"\b(german|ger|deutsch)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EnglishTagRegex = new(@"\b(eng|english|en)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JapaneseTagRegex = new(@"\b(jpn|jap|japanese|ja|jp)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DualJaEnRegex = new(@"(\bja\+en\b|\ben\+ja\b|\bdual[- ]?audio\b|\bdual\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Determines whether a series or movie is an anime based on genres, NFO tags, or Japanese origin hints.
    /// </summary>
    public static bool IsAnime(IEnumerable<string>? genres, IEnumerable<string>? tags = null, string? nfoContent = null, bool hasAnimeProviderId = false)
    {
        if (hasAnimeProviderId)
        {
            return true;
        }

        var genreList = genres?.Where(g => !string.IsNullOrWhiteSpace(g)).ToList() ?? new List<string>();
        if (genreList.Any(g => g.Equals("Anime", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var tagList = tags?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList() ?? new List<string>();
        if (tagList.Any(t => t.Equals("Anime", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(nfoContent))
        {
            if (nfoContent.Contains("<genre>Anime</genre>", StringComparison.OrdinalIgnoreCase) ||
                nfoContent.Contains("<tag>anime</tag>", StringComparison.OrdinalIgnoreCase) ||
                nfoContent.Contains("anilist", StringComparison.OrdinalIgnoreCase) ||
                nfoContent.Contains("myanimelist", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds a <see cref="MediaQualityProfile"/> from Jellyfin <see cref="MediaStream"/> metadata and filename tags.
    /// </summary>
    public static MediaQualityProfile InspectQuality(string filePath, long sizeBytes, IReadOnlyList<MediaStream>? streams = null)
    {
        var name = Path.GetFileName(filePath);
        var profile = new MediaQualityProfile
        {
            SizeBytes = sizeBytes,
            SourceTag = DetectSourceTag(name)
        };

        var audioLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (streams != null)
        {
            foreach (var stream in streams)
            {
                if (stream.Type == MediaStreamType.Video)
                {
                    if ((stream.Height ?? 0) > profile.ResolutionHeight)
                    {
                        profile.ResolutionHeight = stream.Height ?? 0;
                    }
                }
                else if (stream.Type == MediaStreamType.Audio)
                {
                    var lang = NormalizeLang(stream.Language);
                    if (!string.IsNullOrEmpty(lang))
                    {
                        audioLangs.Add(lang);
                    }

                    var codec = $"{stream.Codec} {stream.Profile}";
                    if (LosslessAudioRegex.IsMatch(codec))
                    {
                        profile.HasLosslessAudio = true;
                    }
                }
                else if (stream.Type == MediaStreamType.Subtitle)
                {
                    var lang = NormalizeLang(stream.Language);
                    if (!string.IsNullOrEmpty(lang))
                    {
                        subLangs.Add(lang);
                    }
                }
            }
        }

        // Filename fallback / augmentation
        if (profile.ResolutionHeight == 0)
        {
            if (Res4KRegex.IsMatch(name)) profile.ResolutionHeight = 2160;
            else if (Res1080Regex.IsMatch(name)) profile.ResolutionHeight = 1080;
            else if (Res720Regex.IsMatch(name)) profile.ResolutionHeight = 720;
            else if (Res480Regex.IsMatch(name)) profile.ResolutionHeight = 480;
        }

        profile.ResolutionLabel = profile.ResolutionHeight switch
        {
            >= 2160 => "2160p (4K)",
            >= 1080 => "1080p",
            >= 720 => "720p",
            >= 480 => "480p",
            > 0 => $"{profile.ResolutionHeight}p",
            _ => "Unknown"
        };

        if (RemuxRegex.IsMatch(name))
        {
            profile.IsRemux = true;
            profile.HasLosslessAudio = true;
        }

        if (LosslessAudioRegex.IsMatch(name))
        {
            profile.HasLosslessAudio = true;
        }

        if (GermanTagRegex.IsMatch(name))
        {
            audioLangs.Add("de");
        }

        if (audioLangs.Count == 0)
        {
            if (DualJaEnRegex.IsMatch(name))
            {
                audioLangs.Add("ja");
                audioLangs.Add("en");
            }
            else
            {
                if (JapaneseTagRegex.IsMatch(name)) audioLangs.Add("ja");
                if (EnglishTagRegex.IsMatch(name)) audioLangs.Add("en");
            }
        }

        profile.AudioLanguages = audioLangs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        profile.SubtitleLanguages = subLangs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        return profile;
    }

    /// <summary>
    /// Compares a local/rclone quality profile against AnimeKai HLS (.strm) capabilities.
    /// Flags higher local quality or unavailable languages (such as German audio) with a warning.
    /// </summary>
    public static (MigrationDecision Decision, string? WarningReason) CompareWithAnimeKai(
        MediaQualityProfile local,
        bool episodeFoundOnAnimeKai,
        bool animeKaiHasSub,
        bool animeKaiHasDub)
    {
        if (!episodeFoundOnAnimeKai)
        {
            return (MigrationDecision.NotFound, "No matching episode/movie found on AnimeKai.");
        }

        var warnings = new List<string>();
        if (local.ResolutionHeight > 1080)
        {
            warnings.Add($"Higher resolution locally ({local.ResolutionLabel} > AnimeKai 1080p)");
        }

        if (local.IsRemux)
        {
            warnings.Add("Local file is a lossless Remux");
        }
        else if (local.HasLosslessAudio)
        {
            warnings.Add("Local file has lossless audio (DTS-HD/TrueHD/FLAC)");
        }

        if (local.AudioLanguages.Contains("de", StringComparer.OrdinalIgnoreCase))
        {
            warnings.Add("Local file includes German audio (AnimeKai only offers Japanese sub / English dub)");
        }

        if (local.AudioLanguages.Contains("en", StringComparer.OrdinalIgnoreCase) && !animeKaiHasDub)
        {
            warnings.Add("Local file includes English audio, but AnimeKai only has Japanese sub");
        }

        if (!animeKaiHasSub && !animeKaiHasDub)
        {
            return (MigrationDecision.NotFound, "AnimeKai returned neither sub nor dub streams.");
        }

        if (warnings.Count > 0)
        {
            return (MigrationDecision.WarnBetterQuality, string.Join("; ", warnings));
        }

        return (MigrationDecision.Eligible, null);
    }

    internal static string NormalizeLang(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var l = raw.Trim().ToLowerInvariant();
        return l switch
        {
            "ger" or "deu" or "de" or "german" => "de",
            "eng" or "en" or "english" => "en",
            "jpn" or "jap" or "ja" or "jp" or "japanese" => "ja",
            _ => l.Length >= 2 ? l[..2] : l
        };
    }

    private static string DetectSourceTag(string fileName)
    {
        if (RemuxRegex.IsMatch(fileName)) return "Remux";
        if (fileName.Contains("bluray", StringComparison.OrdinalIgnoreCase) || fileName.Contains("bdrip", StringComparison.OrdinalIgnoreCase)) return "BluRay";
        if (fileName.Contains("web-dl", StringComparison.OrdinalIgnoreCase) || fileName.Contains("webdl", StringComparison.OrdinalIgnoreCase)) return "WEB-DL";
        if (fileName.Contains("webrip", StringComparison.OrdinalIgnoreCase)) return "WEBRip";
        return "Video";
    }
}
