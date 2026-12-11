using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
/// Shared helper for atomic, LRU-cached, seekable MKV remuxing via jellyfin-ffmpeg.
/// </summary>
internal static class MkvRemuxHelper
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RemuxLocks = new();
    private static readonly ConcurrentDictionary<string, DateTime> RecentLiveStreams = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, string StreamUrl, string? AltAudioUrl, int? DurationSeconds, List<ConsumetSubtitle> Subs, int BestVideoIdx, List<(string LangCode, string Title)> AudioTracks, string EffectiveCat)> InputCache = new();

    internal static void MarkLiveStreamed(string provider, string episodeId, string category)
    {
        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        var now = DateTime.UtcNow;
        RecentLiveStreams[$"{provider}|{episodeId}|{cat}"] = now;
        RecentLiveStreams[$"{provider}|{episodeId}"] = now;
    }

    internal static bool WasLiveStreamedRecently(string? mediaPath, string? itemPath)
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in RecentLiveStreams)
        {
            if (now - kvp.Value > TimeSpan.FromHours(3))
            {
                RecentLiveStreams.TryRemove(kvp.Key, out _);
            }
        }

        var text = $"{mediaPath} {itemPath}";
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var kvp in RecentLiveStreams)
        {
            var parts = kvp.Key.Split('|');
            if (parts.Length >= 2 &&
                text.Contains(parts[0], StringComparison.OrdinalIgnoreCase) &&
                text.Contains(parts[1], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string GetConsumetCachePath(string provider, string episodeId, string category = "sub", string? ytDubId = null)
    {
        const string cacheDir = "/tmp/animekai-consumet-cache";
        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        var suffix = cat == "dub" ? "_dub" : string.Empty;
        var ytSuffix = !string.IsNullOrWhiteSpace(ytDubId) ? $"_yt_{ytDubId}" : string.Empty;
        var safeKey = $"{provider}_{episodeId}{suffix}{ytSuffix}".Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
        return Path.Combine(cacheDir, $"{safeKey}.mkv");
    }

    internal static async Task StreamConsumetLiveMkvAsync(
        string consumetBaseUrl,
        string provider,
        string episodeId,
        string category,
        Stream outputStream,
        ILogger logger,
        CancellationToken cancellationToken,
        string? ytDubAudioUrl = null)
    {
        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var resolved = await ResolveFfmpegInputsAsync(consumetBaseUrl, provider, episodeId, cat, cancellationToken).ConfigureAwait(false);
            if (resolved == null)
            {
                return;
            }

            var (streamUrl, altAudioUrl, durationSeconds, subs, bestVideoIdx, audioTracks, effectiveCat) = resolved.Value;
            var isYtDub = !string.IsNullOrWhiteSpace(ytDubAudioUrl);
            var finalAltAudio = isYtDub ? ytDubAudioUrl : altAudioUrl;
            // Sparse subtitle streams make ffprobe (Jellyfin's analyzeduration 200M) wait for the full window on a live pipe,
            // causing endless loading; subtitles are muxed only into the cached file.
            var psi = BuildFfmpegProcessStartInfo(streamUrl, finalAltAudio, effectiveCat, new List<ConsumetSubtitle>(), bestVideoIdx, audioTracks, "pipe:1", isPipe: true, isYtDub: isYtDub);
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return;
            }

            var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                var headBuf = new byte[8192];
                var headRead = 0;
                var headTimedOut = false;
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headCts.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    while (headRead < headBuf.Length)
                    {
                        var n = await proc.StandardOutput.BaseStream.ReadAsync(headBuf.AsMemory(headRead, headBuf.Length - headRead), headCts.Token).ConfigureAwait(false);
                        if (n == 0)
                        {
                            break;
                        }

                        headRead += n;
                        if (headRead >= 1024)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    headTimedOut = true;
                }

                if (headTimedOut || headRead == 0)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already exited */ }
                    logger.LogWarning("Consumet live MKV produced no data ({Reason}) for {Provider}/{Ep} category={Cat}; {Next}", headTimedOut ? "timeout" : "exit", provider, episodeId, cat, cat == "dub" ? "falling back to sub" : "retrying");
                    InputCache.TryRemove($"{provider}_{episodeId}_{cat}", out _);
                    if (cat == "dub")
                    {
                        cat = "sub";
                        continue;
                    }

                    if (attempt < 2)
                    {
                        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    return;
                }

                MarkLiveStreamed(provider, episodeId, cat);
                await outputStream.WriteAsync(headBuf.AsMemory(0, headRead), cancellationToken).ConfigureAwait(false);
                await proc.StandardOutput.BaseStream.CopyToAsync(outputStream, 65536, cancellationToken).ConfigureAwait(false);
                await outputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (proc.ExitCode != 0)
                {
                    var err = await stderrTask.ConfigureAwait(false);
                    logger.LogWarning("Consumet live MKV stream exited with {Code} for {Provider}/{Ep}: {Err}", proc.ExitCode, provider, episodeId, err);
                }

                return;
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* already exited */ }
                throw;
            }
            catch (IOException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* already exited */ }
                return;
            }
        }
    }

    internal static Task<string?> EnsureConsumetMkvAsync(
        string consumetBaseUrl,
        string provider,
        string episodeId,
        ILogger logger,
        CancellationToken cancellationToken) =>
        EnsureConsumetMkvAsync(consumetBaseUrl, provider, episodeId, "sub", logger, cancellationToken);

    internal static async Task<string?> EnsureConsumetMkvAsync(
        string consumetBaseUrl,
        string provider,
        string episodeId,
        string category,
        ILogger logger,
        CancellationToken cancellationToken,
        string? ytDubId = null,
        string? ytDubAudioUrl = null)
    {
        const string cacheDir = "/tmp/animekai-consumet-cache";
        const int maxFiles = 8;
        Directory.CreateDirectory(cacheDir);

        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        var suffix = cat == "dub" ? "_dub" : string.Empty;
        var ytSuffix = !string.IsNullOrWhiteSpace(ytDubId) ? $"_yt_{ytDubId}" : string.Empty;
        var safeKey = $"{provider}_{episodeId}{suffix}{ytSuffix}".Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
        var cachePath = Path.Combine(cacheDir, $"{safeKey}.mkv");
        if (File.Exists(cachePath))
        {
            if (await MkvDualAudioHelper.ValidateMkvVideoDurationAsync(cachePath, null, logger, cancellationToken).ConfigureAwait(false))
            {
                MkvDualAudioHelper.Touch(cachePath);
                return cachePath;
            }

            try { File.Delete(cachePath); } catch (IOException) { /* busy */ }
        }

        var gate = RemuxLocks.GetOrAdd($"c_{safeKey}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(cachePath))
            {
                if (await MkvDualAudioHelper.ValidateMkvVideoDurationAsync(cachePath, null, logger, cancellationToken).ConfigureAwait(false))
                {
                    MkvDualAudioHelper.Touch(cachePath);
                    return cachePath;
                }

                try { File.Delete(cachePath); } catch (IOException) { /* busy */ }
            }

            MkvDualAudioHelper.PruneCache(cacheDir, maxFiles);
            var partPath = $"{cachePath}.part";
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var resolved = await ResolveFfmpegInputsAsync(consumetBaseUrl, provider, episodeId, cat, cancellationToken).ConfigureAwait(false);
                if (resolved == null)
                {
                    return null;
                }

                var (streamUrl, altAudioUrl, durationSeconds, subs, bestVideoIdx, audioTracks, effectiveCat) = resolved.Value;
                var isYtDub = !string.IsNullOrWhiteSpace(ytDubAudioUrl);
                var finalAltAudio = isYtDub ? ytDubAudioUrl : altAudioUrl;
                var psi = BuildFfmpegProcessStartInfo(streamUrl, finalAltAudio, effectiveCat, subs, bestVideoIdx, audioTracks, partPath, isYtDub: isYtDub);

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return null;
                }

                var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);

                var validMkv = proc.ExitCode == 0 && File.Exists(partPath) &&
                    await MkvDualAudioHelper.ValidateMkvVideoDurationAsync(partPath, durationSeconds, logger, cancellationToken).ConfigureAwait(false);

                if (!validMkv)
                {
                    logger.LogWarning("Consumet MKV remux incomplete/failed ({ExitCode}, attempt {Attempt}) for {Provider}/{Ep}: {Err}", proc.ExitCode, attempt + 1, provider, episodeId, stderr);
                    if (File.Exists(partPath))
                    {
                        try { File.Delete(partPath); } catch (IOException) { /* busy */ }
                    }

                    InputCache.TryRemove($"{provider}_{episodeId}_{cat}", out _);
                    if (attempt == 0)
                    {
                        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    return null;
                }

                File.Move(partPath, cachePath, overwrite: true);
                MkvDualAudioHelper.Touch(cachePath);
                return cachePath;
            }

            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(string StreamUrl, string? AltAudioUrl, int? DurationSeconds, List<ConsumetSubtitle> Subs, int BestVideoIdx, List<(string LangCode, string Title)> AudioTracks, string EffectiveCat)?> ResolveFfmpegInputsAsync(
        string consumetBaseUrl,
        string provider,
        string episodeId,
        string category,
        CancellationToken cancellationToken)
    {
        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        var cacheKey = $"{provider}_{episodeId}_{cat}";
        if (InputCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
        {
            return (cached.StreamUrl, cached.AltAudioUrl, cached.DurationSeconds, cached.Subs, cached.BestVideoIdx, cached.AudioTracks, cached.EffectiveCat);
        }

        var gate = RemuxLocks.GetOrAdd($"i_{cacheKey}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (InputCache.TryGetValue(cacheKey, out cached) && cached.ExpiresUtc > DateTime.UtcNow)
            {
                return (cached.StreamUrl, cached.AltAudioUrl, cached.DurationSeconds, cached.Subs, cached.BestVideoIdx, cached.AudioTracks, cached.EffectiveCat);
            }

            var baseUrl = consumetBaseUrl.TrimEnd('/');
            var watchUrl = $"{baseUrl}/anime/{Uri.EscapeDataString(provider)}/watch/{Uri.EscapeDataString(episodeId)}?category={cat}";

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            string? json = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var resp = await http.GetAsync(watchUrl, cancellationToken).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    if ((int)resp.StatusCode != 429 && (int)resp.StatusCode < 500)
                    {
                        return null;
                    }
                }
                catch (HttpRequestException) when (attempt == 0)
                {
                    // Retry once after brief backoff
                }

                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var watch = JsonSerializer.Deserialize<ConsumetWatchResponse>(json);
            var streamUrl = watch?.Sources?.FirstOrDefault(s => s.IsM3U8)?.Url ?? watch?.Sources?.FirstOrDefault()?.Url;
            if (string.IsNullOrWhiteSpace(streamUrl))
            {
                return null;
            }

            var durationSeconds = watch?.DurationSeconds;
            var candidateSubs = (watch?.Subtitles ?? new List<ConsumetSubtitle>())
                .Where(s => !string.IsNullOrWhiteSpace(s.Url))
                .OrderBy(s =>
                {
                    var lang = (s.Lang ?? string.Empty).ToLowerInvariant();
                    if (lang.Contains("german", StringComparison.Ordinal) || lang.Contains("deutsch", StringComparison.Ordinal)) return 0;
                    if (lang.Contains("english", StringComparison.Ordinal)) return 1;
                    if (lang.Contains("japanese", StringComparison.Ordinal)) return 2;
                    return 3;
                })
                .Take(8)
                .ToList();
            var subs = await MkvDualAudioHelper.VerifySubtitlesParallelAsync(http, candidateSubs, cancellationToken).ConfigureAwait(false);
            var effectiveCat = string.Equals(cat, "dub", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(watch?.DubUrl) ? "sub" : cat;
            var (bestVideoIdx, audioTracks) = await MkvDualAudioHelper.ResolveMasterPlaylistInfoAsync(http, streamUrl, cancellationToken).ConfigureAwait(false);
            string? altAudioUrl = null;
            if (audioTracks.Count <= 1 && (string.Equals(effectiveCat, cat, StringComparison.OrdinalIgnoreCase) || subs.Count == 0))
            {
                var (resolvedAltUrl, extraSubs) = await MkvDualAudioHelper.ResolveAltAudioAsync(http, baseUrl, provider, episodeId, effectiveCat, cancellationToken).ConfigureAwait(false);
                altAudioUrl = string.Equals(effectiveCat, cat, StringComparison.OrdinalIgnoreCase) ? resolvedAltUrl : null;
                if (subs.Count == 0 && extraSubs.Count > 0)
                {
                    var verifiedExtra = await MkvDualAudioHelper.VerifySubtitlesParallelAsync(http, extraSubs.Take(8).ToList(), cancellationToken).ConfigureAwait(false);
                    subs.AddRange(verifiedExtra);
                }
            }

            // Pre-flight check first HLS segment so a 429/502 CDN does not stall ffmpeg for 100s+
            if (!await ProbeHlsSegmentHealthyAsync(http, streamUrl, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(altAudioUrl) &&
                    await ProbeHlsSegmentHealthyAsync(http, altAudioUrl, cancellationToken).ConfigureAwait(false))
                {
                    streamUrl = altAudioUrl;
                    altAudioUrl = null;
                    effectiveCat = string.Equals(effectiveCat, "dub", StringComparison.OrdinalIgnoreCase) ? "sub" : effectiveCat;
                    (bestVideoIdx, audioTracks) = await MkvDualAudioHelper.ResolveMasterPlaylistInfoAsync(http, streamUrl, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (!string.IsNullOrWhiteSpace(altAudioUrl) &&
                     !await ProbeHlsSegmentHealthyAsync(http, altAudioUrl, cancellationToken).ConfigureAwait(false))
            {
                altAudioUrl = null;
            }

        InputCache[cacheKey] = (DateTime.UtcNow.AddMinutes(5), streamUrl, altAudioUrl, durationSeconds, subs, bestVideoIdx, audioTracks, effectiveCat);
        return (streamUrl, altAudioUrl, durationSeconds, subs, bestVideoIdx, audioTracks, effectiveCat);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<bool> ProbeHlsSegmentHealthyAsync(HttpClient http, string masterOrVariantUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var body = await http.GetStringAsync(masterOrVariantUrl, cts.Token).ConfigureAwait(false);
            var firstRef = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => !l.StartsWith('#'));
            if (string.IsNullOrWhiteSpace(firstRef))
            {
                return false;
            }

            var nextUrl = Uri.TryCreate(firstRef, UriKind.Absolute, out var abs)
                ? abs.ToString()
                : new Uri(new Uri(masterOrVariantUrl), firstRef).ToString();

            if (nextUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var variantBody = await http.GetStringAsync(nextUrl, cts.Token).ConfigureAwait(false);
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
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static ProcessStartInfo BuildFfmpegProcessStartInfo(
        string streamUrl,
        string? altAudioUrl,
        string category,
        IReadOnlyList<ConsumetSubtitle> subs,
        int bestVideoIdx,
        IReadOnlyList<(string LangCode, string Title)> audioTracks,
        string outputTarget,
        bool isPipe = false,
        bool isYtDub = false)
    {
        var ffmpegPath = File.Exists("/usr/lib/jellyfin-ffmpeg/ffmpeg") ? "/usr/lib/jellyfin-ffmpeg/ffmpeg" : "ffmpeg";
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-fflags");
        psi.ArgumentList.Add("+genpts");
        psi.ArgumentList.Add("-avoid_negative_ts");
        psi.ArgumentList.Add("make_zero");
        psi.ArgumentList.Add("-start_at_zero");
        psi.ArgumentList.Add("-analyzeduration");
        psi.ArgumentList.Add(isPipe ? "1500000" : "5000000");
        psi.ArgumentList.Add("-probesize");
        psi.ArgumentList.Add(isPipe ? "1500000" : "5000000");
        foreach (var opt in new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_on_network_error", "1", "-reconnect_on_http_error", "500,503,504", "-reconnect_delay_max", "2", "-rw_timeout", "15000000", "-i", streamUrl })
        {
            psi.ArgumentList.Add(opt);
        }
        var hasAltAudio = !string.IsNullOrWhiteSpace(altAudioUrl);
        if (hasAltAudio)
        {
            foreach (var opt in new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_on_network_error", "1", "-reconnect_on_http_error", "500,503,504", "-reconnect_delay_max", "2", "-rw_timeout", "15000000", "-i", altAudioUrl! })
            {
                psi.ArgumentList.Add(opt);
            }
        }

        foreach (var sub in subs)
        {
            psi.ArgumentList.Add("-rw_timeout");
            psi.ArgumentList.Add("15000000");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(sub.Url);
        }

        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add($"0:v:{bestVideoIdx}");
        var isDubOnly = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase);
        List<int>? orderedAudio = null;
        if (audioTracks.Count > 1)
        {
            var targetLang = isDubOnly ? "eng" : "jpn";
            var prefIdx = 0;
            for (var i = 0; i < audioTracks.Count; i++)
            {
                if (string.Equals(audioTracks[i].LangCode, targetLang, StringComparison.OrdinalIgnoreCase))
                {
                    prefIdx = i;
                    break;
                }
            }

            orderedAudio = new List<int> { prefIdx };
            var preferredOrder = new[] { "eng", "deu", "jpn", "zho" };
            foreach (var lang in preferredOrder)
            {
                for (var i = 0; i < audioTracks.Count; i++)
                {
                    if (!orderedAudio.Contains(i) && string.Equals(audioTracks[i].LangCode, lang, StringComparison.OrdinalIgnoreCase))
                    {
                        orderedAudio.Add(i);
                    }
                }
            }

            for (var i = 0; i < audioTracks.Count && orderedAudio.Count < 4; i++)
            {
                if (!orderedAudio.Contains(i))
                {
                    orderedAudio.Add(i);
                }
            }

            foreach (var srcIdx in orderedAudio)
            {
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add(bestVideoIdx > 0 ? $"0:p:{bestVideoIdx}:a:{srcIdx}?" : $"0:a:{srcIdx}?");
            }
        }
        else
        {
            var ytFirst = isYtDub && hasAltAudio;
            if (ytFirst)
            {
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("1:a:0?");
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add(bestVideoIdx > 0 ? $"0:p:{bestVideoIdx}:a:0?" : "0:a:0?");
            }
            else
            {
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add(bestVideoIdx > 0 ? $"0:p:{bestVideoIdx}:a:0?" : "0:a:0?");
                if (hasAltAudio)
                {
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add("1:a:0?");
                }
            }
        }
        var subInputOffset = hasAltAudio ? 2 : 1;
        for (var i = 0; i < subs.Count; i++)
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add($"{i + subInputOffset}:s:0?");
        }

        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("copy");
        if (isYtDub && hasAltAudio)
        {
            psi.ArgumentList.Add("-c:a:0");
            psi.ArgumentList.Add("aac");
            psi.ArgumentList.Add("-b:a:0");
            psi.ArgumentList.Add("192k");
            psi.ArgumentList.Add("-filter:a:0");
            psi.ArgumentList.Add("dynaudnorm=f=150:g=15:p=0.95");
            psi.ArgumentList.Add("-c:a:1");
            if (isPipe)
            {
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a:1");
                psi.ArgumentList.Add("192k");
            }
            else
            {
                psi.ArgumentList.Add("copy");
            }
        }
        else
        {
            psi.ArgumentList.Add("-c:a");
            if (isPipe)
            {
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
            }
            else
            {
                psi.ArgumentList.Add("copy");
            }
        }
        psi.ArgumentList.Add("-c:s");
        psi.ArgumentList.Add("srt");
        if (orderedAudio != null)
        {
            for (var outIdx = 0; outIdx < orderedAudio.Count; outIdx++)
            {
                var track = audioTracks[orderedAudio[outIdx]];
                psi.ArgumentList.Add($"-metadata:s:a:{outIdx}");
                psi.ArgumentList.Add($"language={track.LangCode}");
                psi.ArgumentList.Add($"-metadata:s:a:{outIdx}");
                psi.ArgumentList.Add($"title={track.Title}");
                psi.ArgumentList.Add($"-disposition:a:{outIdx}");
                psi.ArgumentList.Add(outIdx == 0 ? "default" : "0");
            }
        }
        else
        {
            var ytDefault = isYtDub && hasAltAudio;
            psi.ArgumentList.Add("-metadata:s:a:0");
            psi.ArgumentList.Add(isDubOnly || ytDefault ? "language=eng" : "language=jpn");
            psi.ArgumentList.Add("-metadata:s:a:0");
            psi.ArgumentList.Add(ytDefault ? "title=English (YouTube Fan-Dub)" : (isDubOnly ? "title=English (Dub)" : "title=Japanese"));
            psi.ArgumentList.Add("-disposition:a:0");
            psi.ArgumentList.Add("default");
            if (hasAltAudio)
            {
                psi.ArgumentList.Add("-metadata:s:a:1");
                psi.ArgumentList.Add(isDubOnly || ytDefault ? "language=jpn" : "language=eng");
                psi.ArgumentList.Add("-metadata:s:a:1");
                psi.ArgumentList.Add(ytDefault ? "title=Original" : (isDubOnly ? "title=Japanese" : "title=English (Dub)"));
                psi.ArgumentList.Add("-disposition:a:1");
                psi.ArgumentList.Add("0");
            }
        }

        for (var i = 0; i < subs.Count; i++)
        {
            var label = string.IsNullOrWhiteSpace(subs[i].Lang) ? $"Subtitle {i + 1}" : subs[i].Lang!.Trim();
            var langCode = ConsumetMetadataEnricher.MapSubtitleLanguage(label);
            psi.ArgumentList.Add($"-metadata:s:s:{i}");
            psi.ArgumentList.Add($"language={langCode}");
            psi.ArgumentList.Add($"-metadata:s:s:{i}");
            psi.ArgumentList.Add($"title={label}");
            psi.ArgumentList.Add($"-disposition:s:{i}");
            psi.ArgumentList.Add("0");
        }

        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("matroska");
        if (isPipe)
        {
            psi.ArgumentList.Add("-live");
            psi.ArgumentList.Add("1");
        }
        psi.ArgumentList.Add(outputTarget);
        return psi;
    }
}
