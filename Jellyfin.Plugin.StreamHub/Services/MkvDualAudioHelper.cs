using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Providers.Consumet;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Helper for dual-audio (Sub + Dub) stream resolution and cache pruning in <see cref="MkvRemuxHelper"/>.
/// </summary>
internal static class MkvDualAudioHelper
{
    internal static async Task<(string? AltAudioUrl, List<ConsumetSubtitle> ExtraSubs)> ResolveAltAudioAsync(
        HttpClient http,
        string baseUrl,
        string provider,
        string episodeId,
        string primaryCategory,
        CancellationToken cancellationToken)
    {
        var altCat = string.Equals(primaryCategory, "dub", StringComparison.OrdinalIgnoreCase) ? "sub" : "dub";
        var altWatchUrl = $"{baseUrl}/anime/{Uri.EscapeDataString(provider)}/watch/{Uri.EscapeDataString(episodeId)}?category={altCat}";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await http.GetAsync(altWatchUrl, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, new List<ConsumetSubtitle>());
            }

            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var watch = JsonSerializer.Deserialize<ConsumetWatchResponse>(json);
            var extraSubs = watch?.Subtitles?.Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList() ?? new List<ConsumetSubtitle>();
            if (string.Equals(altCat, "dub", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(watch?.DubUrl))
            {
                return (null, extraSubs);
            }

            var altUrl = watch?.Sources?.FirstOrDefault(s => s.IsM3U8)?.Url ?? watch?.Sources?.FirstOrDefault()?.Url;
            return (altUrl, extraSubs);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, new List<ConsumetSubtitle>());
        }
        catch (HttpRequestException)
        {
            return (null, new List<ConsumetSubtitle>());
        }
        catch (JsonException)
        {
            return (null, new List<ConsumetSubtitle>());
        }
    }

    internal static string MapHlsAudioLanguage(string rawLang, string title)
    {
        var l = rawLang.ToLowerInvariant();
        if (l is "en" or "eng") return "eng";
        if (l is "ja" or "jpn") return "jpn";
        if (l is "de" or "deu" or "ger") return "deu";
        if (l is "es" or "spa") return "spa";
        if (l is "fr" or "fra" or "fre") return "fra";
        if (l is "it" or "ita") return "ita";
        if (l is "pt" or "por") return "por";
        if (l is "ru" or "rus") return "rus";
        if (l is "ko" or "kor") return "kor";
        if (l is "zh" or "zho" or "chi") return "zho";
        return ConsumetMetadataEnricher.MapSubtitleLanguage(title);
    }

    internal static void PruneCache(string cacheDir, int maxFiles)
    {
        if (!Directory.Exists(cacheDir))
        {
            return;
        }

        var files = new DirectoryInfo(cacheDir)
            .GetFiles("*.mkv")
            .OrderByDescending(f => f.LastAccessTimeUtc)
            .ToList();

        foreach (var stalePart in new DirectoryInfo(cacheDir).GetFiles("*.part"))
        {
            if (stalePart.LastWriteTimeUtc < DateTime.UtcNow.AddMinutes(-15))
            {
                try { stalePart.Delete(); } catch (IOException) { /* busy */ }
            }
        }

        for (var i = Math.Max(0, maxFiles - 1); i < files.Count; i++)
        {
            try { files[i].Delete(); } catch (IOException) { /* busy */ }
        }
    }

    internal static void Touch(string path)
    {
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch (IOException) { /* ignore */ }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Provider, string EpisodeId, string? YtDubId)> NextEpisodeMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> PrefetchCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, long LastWriteTicks)> ValidatedMkvCache = new(StringComparer.OrdinalIgnoreCase);

    internal static void RegisterNextEpisode(string provider, string episodeId, string nextProvider, string nextEpisodeId, string? nextYtDubId = null)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(episodeId) ||
            string.IsNullOrWhiteSpace(nextProvider) || string.IsNullOrWhiteSpace(nextEpisodeId))
        {
            return;
        }

        NextEpisodeMap[$"{provider}:{episodeId}"] = (nextProvider, nextEpisodeId, nextYtDubId);
    }

    internal static void ScheduleNextEpisodePrefetch(
        string consumetUrl,
        string provider,
        string episodeId,
        string category,
        string ytBaseUrl,
        Microsoft.Extensions.Logging.ILogger logger)
    {
        if (!NextEpisodeMap.TryGetValue($"{provider}:{episodeId}", out var next))
        {
            return;
        }

        var cacheKey = $"{next.Provider}:{next.EpisodeId}:{category}:{next.YtDubId ?? string.Empty}";
        var now = DateTime.UtcNow;
        if (PrefetchCooldowns.TryGetValue(cacheKey, out var until) && now < until)
        {
            return;
        }

        PrefetchCooldowns[cacheKey] = now.AddMinutes(30);
        var nextCachePath = MkvRemuxHelper.GetConsumetCachePath(next.Provider, next.EpisodeId, category, next.YtDubId);
        if (File.Exists(nextCachePath))
        {
            return;
        }

        var ytAudioUrl = !string.IsNullOrWhiteSpace(next.YtDubId)
            ? $"{ytBaseUrl.Trim().TrimEnd('/')}/api/youtubePlugin/stream/{Uri.EscapeDataString(next.YtDubId)}/audio.m4a"
            : null;

        _ = Task.Run(async () =>
        {
            try
            {
                logger.LogInformation("Prefetching next episode {Provider}/{EpisodeId} (cat={Cat}, ytDub={Yt})", next.Provider, next.EpisodeId, category, next.YtDubId ?? "none");
                await MkvRemuxHelper.EnsureConsumetMkvAsync(consumetUrl, next.Provider, next.EpisodeId, category, logger, CancellationToken.None, next.YtDubId, ytAudioUrl).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Next-episode prefetch failed for {Provider}/{EpisodeId}", next.Provider, next.EpisodeId);
            }
        });
    }

    internal static async Task<bool> ValidateMkvVideoDurationAsync(
        string filePath,
        int? expectedDurationSeconds,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists || fi.Length <= 0)
        {
            ValidatedMkvCache.TryRemove(filePath, out _);
            return false;
        }

        if (expectedDurationSeconds == null &&
            ValidatedMkvCache.TryGetValue(filePath, out var cached) &&
            cached.Length == fi.Length &&
            cached.LastWriteTicks == fi.LastWriteTimeUtc.Ticks)
        {
            return true;
        }

        var ffprobePath = File.Exists("/usr/lib/jellyfin-ffmpeg/ffprobe") ? "/usr/lib/jellyfin-ffmpeg/ffprobe" : "ffprobe";
        var psi = new ProcessStartInfo
        {
            FileName = ffprobePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration:stream=codec_type,duration:stream_tags=DURATION");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=0");
        psi.ArgumentList.Add(filePath);

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                ValidatedMkvCache[filePath] = (fi.Length, fi.LastWriteTimeUtc.Ticks);
                return true;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                logger.LogWarning("MKV validation ffprobe failed ({Code}) for {Path}", proc.ExitCode, filePath);
                return false;
            }

            var (videoSeconds, formatSeconds) = ParseFfprobeDurations(stdout);
            if (videoSeconds <= 0)
            {
                logger.LogWarning("MKV validation rejected {Path}: missing or zero video duration", filePath);
                return false;
            }

            if (expectedDurationSeconds is > 60 && videoSeconds < expectedDurationSeconds.Value * 0.90)
            {
                logger.LogWarning("MKV validation rejected {Path}: video {Video:F1}s < 90% of expected {Expected}s", filePath, videoSeconds, expectedDurationSeconds.Value);
                return false;
            }

            if (formatSeconds > 60 && videoSeconds < formatSeconds * 0.90)
            {
                logger.LogWarning("MKV validation rejected {Path}: video {Video:F1}s < 90% of container {Format:F1}s", filePath, videoSeconds, formatSeconds);
                return false;
            }

            ValidatedMkvCache[filePath] = (fi.Length, fi.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch (Win32Exception)
        {
            ValidatedMkvCache[filePath] = (fi.Length, fi.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("MKV validation ffprobe timed out for {Path}", filePath);
            return false;
        }
    }

    internal static (double VideoSeconds, double FormatSeconds) ParseFfprobeDurations(string ffprobeOutput)
    {
        double videoSeconds = 0;
        double formatSeconds = 0;
        var inStream = false;
        var inFormat = false;
        var inVideoStream = false;

        foreach (var raw in ffprobeOutput.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line == "[STREAM]")
            {
                inStream = true;
                inFormat = false;
                inVideoStream = false;
                continue;
            }

            if (line == "[/STREAM]")
            {
                inStream = false;
                inVideoStream = false;
                continue;
            }

            if (line == "[FORMAT]")
            {
                inFormat = true;
                inStream = false;
                inVideoStream = false;
                continue;
            }

            if (line == "[/FORMAT]")
            {
                inFormat = false;
                continue;
            }

            if (inStream && line.StartsWith("codec_type=", StringComparison.OrdinalIgnoreCase))
            {
                inVideoStream = string.Equals(line["codec_type=".Length..].Trim(), "video", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inVideoStream && line.StartsWith("TAG:DURATION=", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseDurationTag(line["TAG:DURATION=".Length..].Trim(), out var sec))
                {
                    videoSeconds = Math.Max(videoSeconds, sec);
                }

                continue;
            }

            if (line.StartsWith("duration=", StringComparison.OrdinalIgnoreCase))
            {
                var val = line["duration=".Length..].Trim();
                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) && sec > 0)
                {
                    if (inFormat)
                    {
                        formatSeconds = Math.Max(formatSeconds, sec);
                    }
                    else if (inVideoStream)
                    {
                        videoSeconds = Math.Max(videoSeconds, sec);
                    }
                }
            }
        }

        return (videoSeconds, formatSeconds);
    }

    private static bool TryParseDurationTag(string value, out double seconds)
    {
        seconds = 0;
        var parts = value.Split(':');
        if (parts.Length != 3)
        {
            return false;
        }

        if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var secs))
        {
            seconds = (hours * 3600) + (minutes * 60) + secs;
            return seconds > 0;
        }

        return false;
    }

    internal static async Task<List<ConsumetSubtitle>> VerifySubtitlesParallelAsync(
        HttpClient http,
        IReadOnlyList<ConsumetSubtitle> candidates,
        CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
        {
            return new List<ConsumetSubtitle>();
        }

        var tasks = candidates.Select(async sub =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                using var resp = await http.GetAsync(sub.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                return resp.IsSuccessStatusCode ? sub : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Where(s => s != null).Select(s => s!).ToList();
    }

    internal static async Task<(int BestVideoIdx, List<(string LangCode, string Title)> AudioTracks)> ResolveMasterPlaylistInfoAsync(HttpClient http, string masterM3u8Url, CancellationToken cancellationToken)
    {
        var audioTracks = new List<(string LangCode, string Title)>();
        try
        {
            var text = await http.GetStringAsync(masterM3u8Url, cancellationToken).ConfigureAwait(false);
            var variantIdx = 0;
            var bestIdx = 0;
            long bestBw = -1;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("#EXT-X-MEDIA:TYPE=AUDIO", StringComparison.OrdinalIgnoreCase))
                {
                    var langM = System.Text.RegularExpressions.Regex.Match(line, @"LANGUAGE=""([^""]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var nameM = System.Text.RegularExpressions.Regex.Match(line, @"NAME=""([^""]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var rawLang = langM.Success ? langM.Groups[1].Value.Trim() : string.Empty;
                    var title = nameM.Success ? nameM.Groups[1].Value.Trim() : (string.IsNullOrWhiteSpace(rawLang) ? $"Audio {audioTracks.Count + 1}" : rawLang);
                    audioTracks.Add((MapHlsAudioLanguage(rawLang, title), title));
                    continue;
                }

                if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var m = System.Text.RegularExpressions.Regex.Match(line, @"BANDWIDTH=(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var bw = m.Success && long.TryParse(m.Groups[1].Value, out var val) ? val : 0;
                if (bw >= bestBw)
                {
                    bestBw = bw;
                    bestIdx = variantIdx;
                }

                variantIdx++;
            }

            return (bestIdx, audioTracks);
        }
        catch (Exception)
        {
            return (0, audioTracks);
        }
    }

    /// <summary>
    /// Probes the first video segment and, if present, the first audio track segment of an HLS playlist in parallel
    /// so rate-limited (429/502) CDNs are rejected within 5s instead of stalling ffmpeg.
    /// </summary>
    internal static async Task<bool> ProbeHlsSegmentHealthyAsync(HttpClient http, string masterOrVariantUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var body = await http.GetStringAsync(masterOrVariantUrl, cts.Token).ConfigureAwait(false);
            var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var firstRef = lines.FirstOrDefault(l => !l.StartsWith('#'));
            if (string.IsNullOrWhiteSpace(firstRef))
            {
                return false;
            }

            var probeTasks = new List<Task<bool>>
            {
                ProbeSinglePlaylistFirstSegmentAsync(http, masterOrVariantUrl, firstRef, cts.Token)
            };

            var firstAudioLine = lines.FirstOrDefault(l => l.StartsWith("#EXT-X-MEDIA:TYPE=AUDIO", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(firstAudioLine))
            {
                var uriMatch = System.Text.RegularExpressions.Regex.Match(firstAudioLine, @"URI=""([^""]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (uriMatch.Success && !string.IsNullOrWhiteSpace(uriMatch.Groups[1].Value))
                {
                    probeTasks.Add(ProbeSinglePlaylistFirstSegmentAsync(http, masterOrVariantUrl, uriMatch.Groups[1].Value, cts.Token));
                }
            }

            var results = await Task.WhenAll(probeTasks).ConfigureAwait(false);
            return results.All(ok => ok);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<bool> ProbeSinglePlaylistFirstSegmentAsync(HttpClient http, string baseUrl, string relativeOrAbsoluteRef, CancellationToken cancellationToken)
    {
        var nextUrl = Uri.TryCreate(relativeOrAbsoluteRef, UriKind.Absolute, out var abs)
            ? abs.ToString()
            : new Uri(new Uri(baseUrl), relativeOrAbsoluteRef).ToString();

        if (nextUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var variantBody = await http.GetStringAsync(nextUrl, cancellationToken).ConfigureAwait(false);
            var segRef = variantBody.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => !l.StartsWith('#'));
            if (string.IsNullOrWhiteSpace(segRef))
            {
                return false;
            }

            nextUrl = Uri.TryCreate(segRef, UriKind.Absolute, out var segAbs)
                ? segAbs.ToString()
                : new Uri(new Uri(nextUrl), segRef).ToString();
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, nextUrl);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    internal static List<int> BuildOrderedAudioIndices(IReadOnlyList<(string LangCode, string Title)> audioTracks, string preferredCategory)
    {
        var isDubPreferred = string.Equals(preferredCategory, "dub", StringComparison.OrdinalIgnoreCase);
        var targetLang = isDubPreferred ? "eng" : "jpn";
        var prefIdx = 0;
        for (var i = 0; i < audioTracks.Count; i++)
        {
            if (string.Equals(audioTracks[i].LangCode, targetLang, StringComparison.OrdinalIgnoreCase))
            {
                prefIdx = i;
                break;
            }
        }

        var ordered = new List<int> { prefIdx };
        var preferredOrder = isDubPreferred
            ? new[] { "eng", "deu", "jpn", "zho" }
            : new[] { "jpn", "eng", "deu", "zho" };
        foreach (var lang in preferredOrder)
        {
            for (var i = 0; i < audioTracks.Count; i++)
            {
                if (!ordered.Contains(i) && string.Equals(audioTracks[i].LangCode, lang, StringComparison.OrdinalIgnoreCase))
                {
                    ordered.Add(i);
                }
            }
        }

        for (var i = 0; i < audioTracks.Count && ordered.Count < 4; i++)
        {
            if (!ordered.Contains(i))
            {
                ordered.Add(i);
            }
        }

        return ordered;
    }
}
