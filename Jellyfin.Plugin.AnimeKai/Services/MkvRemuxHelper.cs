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
using Jellyfin.Plugin.AnimeKai.Providers.Consumet;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeKai.Services;

/// <summary>
/// Shared helper for atomic, LRU-cached, seekable MKV remuxing via jellyfin-ffmpeg.
/// </summary>
internal static class MkvRemuxHelper
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RemuxLocks = new();
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, string StreamUrl, string? AltAudioUrl, int? DurationSeconds, List<ConsumetSubtitle> Subs, int BestVideoIdx, List<(string LangCode, string Title)> AudioTracks)> InputCache = new();

    internal static string GetConsumetCachePath(string provider, string episodeId, string category = "sub")
    {
        const string cacheDir = "/tmp/animekai-consumet-cache";
        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        var suffix = cat == "dub" ? "_dub" : string.Empty;
        var safeKey = $"{provider}_{episodeId}{suffix}".Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
        return Path.Combine(cacheDir, $"{safeKey}.mkv");
    }

    internal static async Task StreamConsumetLiveMkvAsync(
        string consumetBaseUrl,
        string provider,
        string episodeId,
        string category,
        Stream outputStream,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var resolved = await ResolveFfmpegInputsAsync(consumetBaseUrl, provider, episodeId, cat, cancellationToken).ConfigureAwait(false);
            if (resolved == null)
            {
                return;
            }

            var (streamUrl, altAudioUrl, durationSeconds, subs, bestVideoIdx, audioTracks) = resolved.Value;
            var psi = BuildFfmpegProcessStartInfo(streamUrl, altAudioUrl, cat, subs, bestVideoIdx, audioTracks, "pipe:1", isPipe: true);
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
                while (headRead < headBuf.Length)
                {
                    var n = await proc.StandardOutput.BaseStream.ReadAsync(headBuf.AsMemory(headRead, headBuf.Length - headRead), cancellationToken).ConfigureAwait(false);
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

                if (headRead == 0)
                {
                    await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                    var err = await stderrTask.ConfigureAwait(false);
                    logger.LogWarning("Consumet live MKV stream exited with {Code} for {Provider}/{Ep}: {Err}", proc.ExitCode, provider, episodeId, err);
                    InputCache.TryRemove($"{provider}_{episodeId}_{cat}", out _);
                    if (attempt == 0)
                    {
                        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    return;
                }

                var firstChunk = durationSeconds is > 0
                    ? InjectMatroskaDuration(headBuf.AsSpan(0, headRead), durationSeconds.Value * 1000.0)
                    : headBuf.AsSpan(0, headRead).ToArray();
                await outputStream.WriteAsync(firstChunk, cancellationToken).ConfigureAwait(false);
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
        CancellationToken cancellationToken)
    {
        const string cacheDir = "/tmp/animekai-consumet-cache";
        const int maxFiles = 5;
        Directory.CreateDirectory(cacheDir);

        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        var suffix = cat == "dub" ? "_dub" : string.Empty;
        var safeKey = $"{provider}_{episodeId}{suffix}".Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
        var cachePath = Path.Combine(cacheDir, $"{safeKey}.mkv");
        if (File.Exists(cachePath))
        {
            MkvDualAudioHelper.Touch(cachePath);
            return cachePath;
        }

        var gate = RemuxLocks.GetOrAdd($"c_{safeKey}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(cachePath))
            {
                MkvDualAudioHelper.Touch(cachePath);
                return cachePath;
            }

            MkvDualAudioHelper.PruneCache(cacheDir, maxFiles);
            var resolved = await ResolveFfmpegInputsAsync(consumetBaseUrl, provider, episodeId, cat, cancellationToken).ConfigureAwait(false);
            if (resolved == null)
            {
                return null;
            }

            var (streamUrl, altAudioUrl, _, subs, bestVideoIdx, audioTracks) = resolved.Value;
            var partPath = $"{cachePath}.part";
            var psi = BuildFfmpegProcessStartInfo(streamUrl, altAudioUrl, cat, subs, bestVideoIdx, audioTracks, partPath);

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return null;
            }

            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0 || !File.Exists(partPath))
            {
                logger.LogWarning("Consumet MKV remux failed ({ExitCode}) for {Provider}/{Ep}: {Err}", proc.ExitCode, provider, episodeId, stderr);
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }

                return null;
            }

            File.Move(partPath, cachePath, overwrite: true);
            MkvDualAudioHelper.Touch(cachePath);
            return cachePath;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(string StreamUrl, string? AltAudioUrl, int? DurationSeconds, List<ConsumetSubtitle> Subs, int BestVideoIdx, List<(string LangCode, string Title)> AudioTracks)?> ResolveFfmpegInputsAsync(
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
            return (cached.StreamUrl, cached.AltAudioUrl, cached.DurationSeconds, cached.Subs, cached.BestVideoIdx, cached.AudioTracks);
        }

        var gate = RemuxLocks.GetOrAdd($"i_{cacheKey}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (InputCache.TryGetValue(cacheKey, out cached) && cached.ExpiresUtc > DateTime.UtcNow)
            {
                return (cached.StreamUrl, cached.AltAudioUrl, cached.DurationSeconds, cached.Subs, cached.BestVideoIdx, cached.AudioTracks);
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
            var subs = new List<ConsumetSubtitle>();
            foreach (var sub in (watch?.Subtitles ?? new List<ConsumetSubtitle>()).Where(s => !string.IsNullOrWhiteSpace(s.Url)))
            {
                try
                {
                    using var subResp = await http.GetAsync(sub.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    if (subResp.IsSuccessStatusCode)
                    {
                        subs.Add(sub);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { /* Skip unreachable subtitle */ }
            }
            var (bestVideoIdx, audioTracks) = await ResolveMasterPlaylistInfoAsync(http, streamUrl, cancellationToken).ConfigureAwait(false);
            string? altAudioUrl = null;
            // Do NOT mux opposite-category audio (sub vs dub video encodes differ slightly in intro length and drift A/V sync).
            // Only fetch missing subtitles from 'sub' when playing 'dub' so English Dub still has synced subtitles.
            if (subs.Count == 0 && string.Equals(cat, "dub", StringComparison.OrdinalIgnoreCase))
            {
                var (_, extraSubs) = await MkvDualAudioHelper.ResolveAltAudioAsync(http, baseUrl, provider, episodeId, cat, cancellationToken).ConfigureAwait(false);
                foreach (var s in extraSubs)
                {
                    try
                    {
                        using var sr = await http.GetAsync(s.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        if (sr.IsSuccessStatusCode) subs.Add(s);
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested == false) { /* skip */ }
                }
            }

            InputCache[cacheKey] = (DateTime.UtcNow.AddMinutes(5), streamUrl, altAudioUrl, durationSeconds, subs, bestVideoIdx, audioTracks);
            return (streamUrl, altAudioUrl, durationSeconds, subs, bestVideoIdx, audioTracks);
        }
        finally
        {
            gate.Release();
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
        bool isPipe = false)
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

        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-fflags");
        psi.ArgumentList.Add("+genpts");
        psi.ArgumentList.Add("-analyzeduration");
        psi.ArgumentList.Add("5000000");
        psi.ArgumentList.Add("-probesize");
        psi.ArgumentList.Add("5000000");
        foreach (var opt in new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5", "-rw_timeout", "15000000", "-i", streamUrl })
        {
            psi.ArgumentList.Add(opt);
        }
        var hasAltAudio = !string.IsNullOrWhiteSpace(altAudioUrl);
        if (hasAltAudio)
        {
            foreach (var opt in new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5", "-rw_timeout", "15000000", "-i", altAudioUrl! })
            {
                psi.ArgumentList.Add(opt);
            }
        }

        foreach (var sub in subs)
        {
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

            orderedAudio = new List<int>(audioTracks.Count) { prefIdx };
            for (var i = 0; i < audioTracks.Count; i++)
            {
                if (i != prefIdx)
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
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add(bestVideoIdx > 0 ? $"0:p:{bestVideoIdx}:a:0?" : "0:a:0?");
            if (hasAltAudio)
            {
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("1:a:0?");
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
            psi.ArgumentList.Add("-metadata:s:a:0");
            psi.ArgumentList.Add(isDubOnly ? "language=eng" : "language=jpn");
            psi.ArgumentList.Add("-metadata:s:a:0");
            psi.ArgumentList.Add(isDubOnly ? "title=English (Dub)" : "title=Japanese");
            psi.ArgumentList.Add("-disposition:a:0");
            psi.ArgumentList.Add("default");
            if (hasAltAudio)
            {
                psi.ArgumentList.Add("-metadata:s:a:1");
                psi.ArgumentList.Add(isDubOnly ? "language=jpn" : "language=eng");
                psi.ArgumentList.Add("-metadata:s:a:1");
                psi.ArgumentList.Add(isDubOnly ? "title=Japanese" : "title=English (Dub)");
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
        psi.ArgumentList.Add(outputTarget);
        return psi;
    }

    private static byte[] InjectMatroskaDuration(ReadOnlySpan<byte> header, double durationMs)
    {
        var pos = 0;
        var idx = -1;
        while (pos + 4 <= header.Length)
        {
            var rel = header[pos..].IndexOf(new byte[] { 0x15, 0x49, 0xA9, 0x66 });
            if (rel < 0)
            {
                break;
            }

            var cand = pos + rel;
            if (cand < 3 || header[cand - 3] != 0x53 || header[cand - 2] != 0xAB || header[cand - 1] != 0x84)
            {
                idx = cand;
                break;
            }

            pos = cand + 4;
        }

        if (idx < 0 || idx + 5 >= header.Length)
        {
            return header.ToArray();
        }

        var b0 = header[idx + 4];
        byte mask = 0x80;
        var width = 1;
        while ((b0 & mask) == 0 && width < 8)
        {
            mask >>= 1;
            width++;
        }

        if (idx + 4 + width > header.Length)
        {
            return header.ToArray();
        }

        long val = b0 & ~mask;
        for (var j = 1; j < width; j++)
        {
            val = (val << 8) | header[idx + 4 + j];
        }

        var newVal = val + 11;
        var enc = new byte[width];
        for (var j = width - 1; j >= 0; j--)
        {
            enc[j] = (byte)(newVal & 0xFF);
            newVal >>= 8;
        }

        enc[0] |= mask;
        var durBytes = BitConverter.GetBytes(durationMs);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(durBytes);
        }

        var result = new byte[header.Length + 11];
        header[..(idx + 4)].CopyTo(result);
        enc.CopyTo(result, idx + 4);
        result[idx + 4 + width] = 0x44;
        result[idx + 4 + width + 1] = 0x89;
        result[idx + 4 + width + 2] = 0x88;
        durBytes.CopyTo(result, idx + 4 + width + 3);
        header[(idx + 4 + width)..].CopyTo(result.AsSpan(idx + 4 + width + 11));
        return result;
    }

    private static async Task<(int BestVideoIdx, List<(string LangCode, string Title)> AudioTracks)> ResolveMasterPlaylistInfoAsync(HttpClient http, string masterM3u8Url, CancellationToken cancellationToken)
    {
        var audioTracks = new List<(string LangCode, string Title)>();
        try
        {
            var text = await http.GetStringAsync(masterM3u8Url, cancellationToken).ConfigureAwait(false);
            var lines = text.Split('\n');
            var variantIdx = 0;
            var bestIdx = 0;
            long bestBw = -1;
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.StartsWith("#EXT-X-MEDIA:TYPE=AUDIO", StringComparison.OrdinalIgnoreCase))
                {
                    var langM = System.Text.RegularExpressions.Regex.Match(line, @"LANGUAGE=""([^""]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var nameM = System.Text.RegularExpressions.Regex.Match(line, @"NAME=""([^""]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var rawLang = langM.Success ? langM.Groups[1].Value.Trim() : string.Empty;
                    var title = nameM.Success ? nameM.Groups[1].Value.Trim() : (string.IsNullOrWhiteSpace(rawLang) ? $"Audio {audioTracks.Count + 1}" : rawLang);
                    var langCode = MkvDualAudioHelper.MapHlsAudioLanguage(rawLang, title);
                    audioTracks.Add((langCode, title));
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
}
