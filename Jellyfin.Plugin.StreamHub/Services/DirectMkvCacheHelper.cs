using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Provides stabilized live Matroska piping and atomic LRU-cached seekable MKV remuxing
/// for <see cref="Controllers.DirectStreamController"/>.
/// </summary>
internal static class DirectMkvCacheHelper
{
    private const string CacheDir = "/tmp/animekai-direct-cache";
    private const int MaxCacheFiles = 8;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RemuxLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<string?>> InProgressRemuxes = new(StringComparer.OrdinalIgnoreCase);

    internal static string GetCachePath(string cacheKey)
    {
        var safeKey = SanitizeKey(cacheKey);
        return Path.Combine(CacheDir, $"{safeKey}.mkv");
    }

    internal static Task<string?>? GetInProgressTask(string cacheKey) =>
        InProgressRemuxes.TryGetValue(SanitizeKey(cacheKey), out var task) && !task.IsCompleted ? task : null;

    internal static Task<string?> StartOrJoinBackgroundRemux(
        string cacheKey,
        Func<List<string>> buildDiskArgs,
        ILogger logger)
    {
        var safeKey = SanitizeKey(cacheKey);
        return InProgressRemuxes.GetOrAdd(safeKey, _ => Task.Run(async () =>
        {
            try
            {
                return await EnsureCachedMkvCoreAsync(safeKey, buildDiskArgs, logger, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                InProgressRemuxes.TryRemove(safeKey, out Task<string?>? _);
            }
        }));
    }

    internal static async Task<string?> EnsureCachedMkvAsync(
        string cacheKey,
        Func<List<string>> buildDiskArgs,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var safeKey = SanitizeKey(cacheKey);
        if (InProgressRemuxes.TryGetValue(safeKey, out var existing))
        {
            return await existing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await EnsureCachedMkvCoreAsync(safeKey, buildDiskArgs, logger, cancellationToken).ConfigureAwait(false);
    }

    internal readonly record struct DualAudioSyncDecision(bool UseDubVideo, bool IncludeAltAudio, double? SubDurationSec, double? DubDurationSec);

    private const double MaxDualAudioDurationDeltaSeconds = 0.75;

    internal static async Task<double?> ProbeDurationSecondsAsync(
        string url,
        string userAgent,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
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
        psi.ArgumentList.Add("-user_agent");
        psi.ArgumentList.Add(userAgent ?? string.Empty);
        psi.ArgumentList.Add("-rw_timeout");
        psi.ArgumentList.Add("6000000");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(url);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            var outputTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var raw = (await outputTask.ConfigureAwait(false)).Trim();
            if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dur) &&
                dur > 10.0 && double.IsFinite(dur))
            {
                return dur;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug(ex, "ffprobe duration check failed for DirectStream URL");
        }

        return null;
    }

    internal static DualAudioSyncDecision EvaluateDualAudioSync(double? subDurationSec, double? dubDurationSec, bool preferEng)
    {
        if (subDurationSec is > 10 && dubDurationSec is > 10)
        {
            var delta = Math.Abs(dubDurationSec.Value - subDurationSec.Value);
            if (delta <= MaxDualAudioDurationDeltaSeconds)
            {
                return new DualAudioSyncDecision(UseDubVideo: false, IncludeAltAudio: true, subDurationSec, dubDurationSec);
            }

            // Duration mismatch (e.g. Crunchyroll intro bumper in dub only): never cross-mux mismatched video/audio.
            return new DualAudioSyncDecision(UseDubVideo: preferEng, IncludeAltAudio: false, subDurationSec, dubDurationSec);
        }

        // Unverified durations: keep native A/V pair for the preferred language to avoid silent desync.
        return new DualAudioSyncDecision(UseDubVideo: preferEng, IncludeAltAudio: false, subDurationSec, dubDurationSec);
    }

    internal static async Task<DualAudioSyncDecision> ResolveDualAudioSyncAsync(
        Playback subTicket,
        Playback dubTicket,
        bool preferEng,
        string label,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var subTask = ProbeDurationSecondsAsync(subTicket.Url, subTicket.Secret, logger, cancellationToken);
        var dubTask = ProbeDurationSecondsAsync(dubTicket.Url, dubTicket.Secret, logger, cancellationToken);
        await Task.WhenAll(subTask, dubTask).ConfigureAwait(false);
        var decision = EvaluateDualAudioSync(subTask.Result, dubTask.Result, preferEng);
        if (!decision.IncludeAltAudio)
        {
            logger?.LogInformation(
                "DirectStream dual-audio sync guard for {Label}: sub={Sub}s dub={Dub}s preferEng={PreferEng} -> useDubVideo={UseDubVideo} (omitting mismatched alt track)",
                label,
                decision.SubDurationSec?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "?",
                decision.DubDurationSec?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "?",
                preferEng,
                decision.UseDubVideo);
        }

        return decision;
    }

    internal static List<string> BuildFfmpegArgs(
        Playback ticket,
        ResolvedVideo resolved,
        Playback? dubTicket,
        bool preferEng,
        string? audioLang,
        string outputTarget,
        bool isPipe,
        bool useDubVideo = false,
        bool includeAltAudio = true)
    {
        var dubOnlyMode = dubTicket is not null && useDubVideo && !includeAltAudio;
        var primaryTicket = dubOnlyMode ? dubTicket! : ticket;
        var secondaryTicket = (!dubOnlyMode && includeAltAudio) ? dubTicket : null;

        var args = new List<string>
        {
            "-nostdin", "-hide_banner", "-loglevel", "warning",
            "-fflags", "+genpts",
            "-avoid_negative_ts", "make_zero",
            "-start_at_zero",
            "-analyzeduration", isPipe ? "1500000" : "5000000",
            "-probesize", isPipe ? "1500000" : "5000000",
            "-user_agent", primaryTicket.Secret,
            "-reconnect", "1", "-reconnect_streamed", "1",
            "-reconnect_on_network_error", "1", "-reconnect_on_http_error", "429,500,502,503,504",
            "-reconnect_delay_max", "2", "-rw_timeout", "15000000",
            "-i", primaryTicket.Url
        };

        var subStartIndex = 1;
        if (secondaryTicket is not null)
        {
            args.AddRange([
                "-user_agent", secondaryTicket.Secret,
                "-reconnect", "1", "-reconnect_streamed", "1",
                "-reconnect_on_network_error", "1", "-reconnect_on_http_error", "429,500,502,503,504",
                "-reconnect_delay_max", "2", "-rw_timeout", "15000000",
                "-i", secondaryTicket.Url
            ]);
            subStartIndex = 2;
        }

        // Sparse VTT subtitle inputs stall live pipe probing/muxing; mux subtitles only into the cached file.
        // Skip sub-sourced subtitles when playing dub-only video due to duration/intro mismatch.
        var subs = dubOnlyMode ? [] : (resolved.Subtitles ?? []);
        var subUrls = (isPipe || dubOnlyMode) ? [] : ticket.Subtitles.Take(8).ToList();
        foreach (var subUrl in subUrls)
        {
            args.AddRange(["-rw_timeout", "15000000", "-i", subUrl]);
        }

        if (dubOnlyMode)
        {
            args.AddRange(["-map", "0:v:0?", "-map", "0:a:0?", "-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=English"]);
        }
        else if (preferEng && secondaryTicket is not null)
        {
            args.AddRange(["-map", "0:v:0?", "-map", "1:a:0?", "-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=English"]);
            args.AddRange(["-map", "0:a:0?", "-metadata:s:a:1", "language=jpn", "-metadata:s:a:1", "title=Japanese"]);
        }
        else
        {
            args.AddRange(["-map", "0:v:0?", "-map", "0:a:0?"]);
            if (!string.IsNullOrEmpty(audioLang))
            {
                args.AddRange(["-metadata:s:a:0", $"language={audioLang}", "-metadata:s:a:0", audioLang == "jpn" ? "title=Japanese" : $"title={audioLang}"]);
            }

            if (secondaryTicket is not null)
            {
                args.AddRange(["-map", "1:a:0?", "-metadata:s:a:1", "language=eng", "-metadata:s:a:1", "title=English"]);
            }
        }

        for (var i = 0; i < subUrls.Count; i++)
        {
            var meta = i < subs.Count ? subs[i] : null;
            args.AddRange([
                "-map", $"{i + subStartIndex}:s:0?",
                $"-metadata:s:s:{i}", $"title={meta?.Label ?? "Subtitles"}",
                $"-metadata:s:s:{i}", $"language={meta?.Language ?? "eng"}"
            ]);
        }

        if (isPipe)
        {
            args.AddRange(["-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-f", "matroska", outputTarget]);
        }
        else
        {
            args.AddRange(["-c:v", "copy", "-c:a", "copy", "-c:s", "srt", "-f", "matroska", outputTarget]);
        }

        return args;
    }

    internal static async Task StreamLiveAsync(
        Func<bool, List<string>> buildPipeArgs,
        bool hasDubTicket,
        Stream outputStream,
        string label,
        ILogger logger,
        CancellationToken cancellationToken,
        Action? onLiveStarted = null)
    {
        var ffmpegPath = File.Exists("/usr/lib/jellyfin-ffmpeg/ffmpeg") ? "/usr/lib/jellyfin-ffmpeg/ffmpeg" : "ffmpeg";
        var includeDub = hasDubTicket;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var args = buildPipeArgs(includeDub);
            using var proc = StartFfmpeg(ffmpegPath, args);
            if (proc is null)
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
                    KillProcess(proc);
                    var err = (await stderrTask.ConfigureAwait(false)).Trim();
                    logger.LogWarning(
                        "DirectStream live MKV produced no data ({Reason}, attempt {Attempt}, dub={Dub}) for {Label}: {Err}",
                        headTimedOut ? "timeout" : "exit",
                        attempt + 1,
                        includeDub,
                        label,
                        err);
                    if (attempt == 0)
                    {
                        includeDub = false;
                        continue;
                    }

                    return;
                }

                onLiveStarted?.Invoke();
                await outputStream.WriteAsync(headBuf.AsMemory(0, headRead), cancellationToken).ConfigureAwait(false);
                await proc.StandardOutput.BaseStream.CopyToAsync(outputStream, 65536, cancellationToken).ConfigureAwait(false);
                await outputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (proc.ExitCode != 0 && !cancellationToken.IsCancellationRequested)
                {
                    var err = (await stderrTask.ConfigureAwait(false)).Trim();
                    if (!string.IsNullOrWhiteSpace(err))
                    {
                        logger.LogWarning("DirectStream ffmpeg exited {Code} for {Label}: {Stderr}", proc.ExitCode, label, err);
                    }
                }

                return;
            }
            catch (OperationCanceledException)
            {
                KillProcess(proc);
                throw;
            }
            catch (IOException)
            {
                KillProcess(proc);
                return;
            }
        }
    }

    private static async Task<string?> EnsureCachedMkvCoreAsync(
        string safeKey,
        Func<List<string>> buildDiskArgs,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(CacheDir);
        var cachePath = Path.Combine(CacheDir, $"{safeKey}.mkv");
        if (File.Exists(cachePath))
        {
            if (await MkvDualAudioHelper.ValidateMkvVideoDurationAsync(cachePath, null, logger, cancellationToken).ConfigureAwait(false))
            {
                MkvDualAudioHelper.Touch(cachePath);
                return cachePath;
            }

            try { File.Delete(cachePath); } catch (IOException) { /* busy */ }
        }

        var gate = RemuxLocks.GetOrAdd(safeKey, _ => new SemaphoreSlim(1, 1));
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

            MkvDualAudioHelper.PruneCache(CacheDir, MaxCacheFiles);
            var partPath = $"{cachePath}.part";
            var ffmpegPath = File.Exists("/usr/lib/jellyfin-ffmpeg/ffmpeg") ? "/usr/lib/jellyfin-ffmpeg/ffmpeg" : "ffmpeg";
            var args = buildDiskArgs();
            using var proc = StartFfmpeg(ffmpegPath, args);
            if (proc is null)
            {
                return null;
            }

            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            var validMkv = proc.ExitCode == 0 &&
                File.Exists(partPath) &&
                await MkvDualAudioHelper.ValidateMkvVideoDurationAsync(partPath, null, logger, cancellationToken).ConfigureAwait(false);

            if (!validMkv)
            {
                logger.LogWarning("DirectStream MKV cache remux failed ({Code}) for {Key}: {Err}", proc.ExitCode, safeKey, stderr);
                if (File.Exists(partPath))
                {
                    try { File.Delete(partPath); } catch (IOException) { /* busy */ }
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

    private static Process? StartFfmpeg(string ffmpegPath, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        return Process.Start(psi);
    }

    private static void KillProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // already exited
        }
    }

    private static string SanitizeKey(string cacheKey) =>
        cacheKey.Replace('/', '_').Replace('\\', '_').Replace(' ', '_').Replace(':', '_');
}
