using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeKai.Providers.Consumet;

namespace Jellyfin.Plugin.AnimeKai.Services;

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
            var altUrl = watch?.Sources?.FirstOrDefault(s => s.IsM3U8)?.Url ?? watch?.Sources?.FirstOrDefault()?.Url;
            var extraSubs = watch?.Subtitles?.Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList() ?? new List<ConsumetSubtitle>();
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
}
