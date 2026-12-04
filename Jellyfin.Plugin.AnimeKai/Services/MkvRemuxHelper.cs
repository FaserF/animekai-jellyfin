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
    private static readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, string StreamUrl, string? DubUrl, double DubOffsetSec, int? DurationSeconds, List<ConsumetSubtitle> Subs, int BestVideoIdx)> InputCache = new();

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
        var resolved = await ResolveFfmpegInputsAsync(consumetBaseUrl, provider, episodeId, cat, cancellationToken).ConfigureAwait(false);
        if (resolved == null)
        {
            return;
        }

        var (streamUrl, dubUrl, dubOffsetSec, durationSeconds, subs, bestVideoIdx) = resolved.Value;
        var psi = BuildFfmpegProcessStartInfo(streamUrl, dubUrl, dubOffsetSec, cat, subs, bestVideoIdx, "pipe:1", isPipe: true);
        using var proc = Process.Start(psi);
        if (proc == null)
        {
            return;
        }

        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            if (durationSeconds is > 0)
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

                if (headRead > 0)
                {
                    var patched = InjectMatroskaDuration(headBuf.AsSpan(0, headRead), durationSeconds.Value * 1000.0);
                    await outputStream.WriteAsync(patched, cancellationToken).ConfigureAwait(false);
                }
            }

            await proc.StandardOutput.BaseStream.CopyToAsync(outputStream, 65536, cancellationToken).ConfigureAwait(false);
            await outputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                var err = await stderrTask.ConfigureAwait(false);
                logger.LogWarning("Consumet live MKV stream exited with {Code} for {Provider}/{Ep}: {Err}", proc.ExitCode, provider, episodeId, err);
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process already exited
            }

            throw;
        }
        catch (IOException)
        {
            // Client disconnected (e.g. ffprobe finished reading header or player stopped)
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process already exited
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
        const int maxFiles = 2;
        Directory.CreateDirectory(cacheDir);

        var cat = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase) ? "dub" : "sub";
        var suffix = cat == "dub" ? "_dub" : string.Empty;
        var safeKey = $"{provider}_{episodeId}{suffix}".Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
        var cachePath = Path.Combine(cacheDir, $"{safeKey}.mkv");
        if (File.Exists(cachePath))
        {
            Touch(cachePath);
            return cachePath;
        }

        var gate = RemuxLocks.GetOrAdd($"c_{safeKey}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(cachePath))
            {
                Touch(cachePath);
                return cachePath;
            }

            PruneCache(cacheDir, maxFiles);
            var resolved = await ResolveFfmpegInputsAsync(consumetBaseUrl, provider, episodeId, cat, cancellationToken).ConfigureAwait(false);
            if (resolved == null)
            {
                return null;
            }

            var (streamUrl, dubUrl, dubOffsetSec, _, subs, bestVideoIdx) = resolved.Value;
            var partPath = $"{cachePath}.part";
            var psi = BuildFfmpegProcessStartInfo(streamUrl, dubUrl, dubOffsetSec, cat, subs, bestVideoIdx, partPath);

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
            Touch(cachePath);
            return cachePath;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(string StreamUrl, string? DubUrl, double DubOffsetSec, int? DurationSeconds, List<ConsumetSubtitle> Subs, int BestVideoIdx)?> ResolveFfmpegInputsAsync(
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
            return (cached.StreamUrl, cached.DubUrl, cached.DubOffsetSec, cached.DurationSeconds, cached.Subs, cached.BestVideoIdx);
        }

        var gate = RemuxLocks.GetOrAdd($"i_{cacheKey}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (InputCache.TryGetValue(cacheKey, out cached) && cached.ExpiresUtc > DateTime.UtcNow)
            {
                return (cached.StreamUrl, cached.DubUrl, cached.DubOffsetSec, cached.DurationSeconds, cached.Subs, cached.BestVideoIdx);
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

            var dubUrl = cat == "sub" && !string.IsNullOrWhiteSpace(watch?.DubUrl) ? watch.DubUrl : null;
            var durationSeconds = watch?.DurationSeconds;
            var subs = (watch?.Subtitles ?? new List<ConsumetSubtitle>())
                .Where(s => !string.IsNullOrWhiteSpace(s.Url))
                .ToList();
            var bestVideoIdx = await ResolveBestVideoStreamIndexAsync(http, streamUrl, cancellationToken).ConfigureAwait(false);
            var dubOffsetSec = 0.0;
            if (!string.IsNullOrWhiteSpace(dubUrl))
            {
                var tSub = ProbeTimingAsync(streamUrl, cancellationToken);
                var tDub = ProbeTimingAsync(dubUrl, cancellationToken);
                await Task.WhenAll(tSub, tDub).ConfigureAwait(false);
                if (tSub.Result.StartTime.HasValue && tDub.Result.StartTime.HasValue)
                {
                    dubOffsetSec = tSub.Result.StartTime.Value - tDub.Result.StartTime.Value;
                }

                if (tSub.Result.Duration.HasValue && tDub.Result.Duration.HasValue)
                {
                    var durDelta = tDub.Result.Duration.Value - tSub.Result.Duration.Value;
                    if (Math.Abs(durDelta) is >= 0.5 and <= 15.0)
                    {
                        dubOffsetSec -= durDelta;
                    }
                }
            }

            InputCache[cacheKey] = (DateTime.UtcNow.AddMinutes(5), streamUrl, dubUrl, dubOffsetSec, durationSeconds, subs, bestVideoIdx);
            return (streamUrl, dubUrl, dubOffsetSec, durationSeconds, subs, bestVideoIdx);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(double? StartTime, double? Duration)> ProbeTimingAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            var ffprobe = File.Exists("/usr/lib/jellyfin-ffmpeg/ffprobe") ? "/usr/lib/jellyfin-ffmpeg/ffprobe" : "ffprobe";
            var psi = new ProcessStartInfo { FileName = ffprobe, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-v", "error", "-show_entries", "format=start_time,duration", "-of", "default=noprint_wrappers=1", url })
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc == null) return (null, null);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var output = await proc.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            double? startTime = null, duration = null;
            foreach (var line in output.Split('\n').Select(l => l.Trim()))
            {
                if (line.StartsWith("start_time=", StringComparison.OrdinalIgnoreCase) && double.TryParse(line[11..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var st)) startTime = st;
                else if (line.StartsWith("duration=", StringComparison.OrdinalIgnoreCase) && double.TryParse(line[9..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dur)) duration = dur;
            }
            return (startTime, duration);
        }
        catch { return (null, null); }
    }

    private static ProcessStartInfo BuildFfmpegProcessStartInfo(
        string streamUrl,
        string? dubUrl,
        double dubOffsetSec,
        string category,
        IReadOnlyList<ConsumetSubtitle> subs,
        int bestVideoIdx,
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
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(streamUrl);

        var hasDub = !string.IsNullOrWhiteSpace(dubUrl);
        if (hasDub)
        {
            if (Math.Abs(dubOffsetSec) > 0.05)
            {
                psi.ArgumentList.Add("-itsoffset");
                psi.ArgumentList.Add(dubOffsetSec.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(dubUrl!);
        }

        foreach (var sub in subs)
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(sub.Url);
        }

        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add($"0:v:{bestVideoIdx}");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a?");
        if (hasDub)
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("1:a?");
            psi.ArgumentList.Add("-max_interleave_delta");
            psi.ArgumentList.Add("500000");
        }
        var subInputOffset = hasDub ? 2 : 1;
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
        var isDubOnly = string.Equals(category, "dub", StringComparison.OrdinalIgnoreCase);
        psi.ArgumentList.Add("-metadata:s:a:0");
        psi.ArgumentList.Add(isDubOnly ? "language=eng" : "language=jpn");
        psi.ArgumentList.Add("-metadata:s:a:0");
        psi.ArgumentList.Add(isDubOnly ? "title=English (Dub)" : "title=Japanese");
        if (hasDub)
        {
            psi.ArgumentList.Add("-metadata:s:a:1");
            psi.ArgumentList.Add("language=eng");
            psi.ArgumentList.Add("-metadata:s:a:1");
            psi.ArgumentList.Add("title=English (Dub)");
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

    private static async Task<int> ResolveBestVideoStreamIndexAsync(HttpClient http, string masterM3u8Url, CancellationToken cancellationToken)
    {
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

            return bestIdx;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static void PruneCache(string cacheDir, int maxFiles)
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

        for (var i = maxFiles - 1; i < files.Count; i++)
        {
            try { files[i].Delete(); } catch (IOException) { /* busy */ }
        }
    }

    private static void Touch(string path)
    {
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch (IOException) { /* ignore */ }
    }
}
