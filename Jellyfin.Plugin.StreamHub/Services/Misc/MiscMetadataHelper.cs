using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Misc;

namespace Jellyfin.Plugin.StreamHub.Services.Misc;

/// <summary>
/// Maps Misc video attributes to Jellyfin NFO metadata and optionally generates
/// harmless, uniquely identifiable placeholder titles and poster PNGs.
/// </summary>
public static class MiscMetadataHelper
{
    /// <summary>
    /// Builds a complete Jellyfin &lt;movie&gt; NFO document with all available metadata attributes.
    /// </summary>
    public static XDocument BuildNfo(
        PluginConfiguration config,
        MiscVideoItem item,
        string forcedTag,
        string? localPosterFileName = null)
    {
        var disguise = config.MiscDisguiseMetadata;
        var title = disguise ? BuildDisguisedTitle(item) : item.Title;
        var plot = disguise ? BuildDisguisedPlot(item) : (item.Description ?? string.Empty);

        var root = new XElement("movie",
            new XElement("title", title),
            new XElement("sorttitle", title),
            new XElement("plot", plot),
            new XElement("mpaa", "FSK 18"),
            new XElement("customrating", "FSK 18"),
            new XElement("uniqueid",
                new XAttribute("type", "streamhub-misc"),
                new XAttribute("default", "true"),
                $"{item.Provider}:{item.ExternalId}"),
            new XElement("tag", forcedTag));

        if (item.DurationSeconds > 0)
        {
            var minutes = Math.Max(1, (int)Math.Round(item.DurationSeconds / 60.0));
            root.Add(new XElement("runtime", minutes));
        }

        if (item.PublishedAt.HasValue)
        {
            root.Add(new XElement("premiered", item.PublishedAt.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            root.Add(new XElement("year", item.PublishedAt.Value.Year));
        }

        var studio = !string.IsNullOrWhiteSpace(item.Creator) && !disguise
            ? item.Creator.Trim()
            : ProviderDisplayLabel(item.Provider, disguise);
        root.Add(new XElement("studio", studio));

        if (!disguise && !string.IsNullOrWhiteSpace(item.Creator))
        {
            root.Add(new XElement("actor",
                new XElement("name", item.Creator.Trim()),
                new XElement("role", "Creator")));
        }

        if (disguise)
        {
            root.Add(new XElement("genre", "Archive"));
        }
        else
        {
            root.Add(new XElement("genre", string.Equals(item.Provider, "hentai", StringComparison.OrdinalIgnoreCase) ? "Animation" : "Adult"));
            foreach (var extraTag in item.Tags
                .Where(t => !string.IsNullOrWhiteSpace(t) && !string.Equals(t, forcedTag, StringComparison.OrdinalIgnoreCase))
                .Take(10))
            {
                root.Add(new XElement("tag", extraTag.Trim()));
            }
        }

        if (disguise && !string.IsNullOrWhiteSpace(localPosterFileName))
        {
            root.Add(new XElement("thumb", localPosterFileName));
        }
        else if (!disguise && !string.IsNullOrWhiteSpace(item.ThumbnailUrl))
        {
            root.Add(new XElement("thumb", item.ThumbnailUrl));
        }

        return new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
    }

    /// <summary>
    /// Builds a neutral, harmless, yet uniquely identifiable title (e.g., "Archive Clip [EP-abc123] (12m)").
    /// </summary>
    public static string BuildDisguisedTitle(MiscVideoItem item)
    {
        var prefix = ProviderCode(item.Provider);
        var shortId = item.ExternalId.Length > 10 ? item.ExternalId[..10] : item.ExternalId;
        var durationLabel = item.DurationSeconds > 0
            ? $" ({Math.Max(1, (int)Math.Round(item.DurationSeconds / 60.0))}m)"
            : string.Empty;
        return $"Archive Clip [{prefix}-{shortId}]{durationLabel}";
    }

    /// <summary>
    /// Builds a neutral plot summary containing no explicit keywords.
    /// </summary>
    public static string BuildDisguisedPlot(MiscVideoItem item)
    {
        var prefix = ProviderCode(item.Provider);
        var durationLabel = item.DurationSeconds > 0
            ? $", {Math.Max(1, (int)Math.Round(item.DurationSeconds / 60.0))} min"
            : string.Empty;
        return $"Archived media item ({prefix} #{item.ExternalId}{durationLabel}).";
    }

    /// <summary>
    /// Writes a valid 300x450 neutral dark-slate PNG poster with a provider-colored accent header
    /// so disguised items have a clean, harmless cover in Jellyfin.
    /// </summary>
    public static void WriteNeutralPosterPng(string filePath, string provider, string externalId)
    {
        const int width = 300;
        const int height = 450;

        // Deterministic subtle accent color per provider + ID hash
        var hash = Math.Abs(StringComparer.Ordinal.GetHashCode($"{provider}:{externalId}"));
        var (accentR, accentG, accentB) = provider.ToLowerInvariant() switch
        {
            "eporner" => ((byte)79, (byte)70, (byte)(200 + (hash % 40))),
            "redtube" => ((byte)20, (byte)(140 + (hash % 40)), (byte)160),
            "hentai" => ((byte)130, (byte)90, (byte)(200 + (hash % 40))),
            _ => ((byte)100, (byte)116, (byte)139)
        };

        // Raw scanlines: 1 filter byte (0) + width * 3 RGB bytes per row
        var stride = 1 + (width * 3);
        var raw = new byte[stride * height];

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * stride;
            raw[rowOffset] = 0; // Filter type: None
            var isHeaderBand = y >= 24 && y < 38;
            var isFooterBand = y >= height - 38 && y < height - 24;
            var isCenterCard = y >= 150 && y < 300;

            for (var x = 0; x < width; x++)
            {
                var px = rowOffset + 1 + (x * 3);
                byte r = 24, g = 30, b = 46; // Dark slate background

                if ((isHeaderBand || isFooterBand) && x >= 24 && x < width - 24)
                {
                    r = accentR;
                    g = accentG;
                    b = accentB;
                }
                else if (isCenterCard && x >= 40 && x < width - 40)
                {
                    r = 36;
                    g = 45;
                    b = 66;
                }

                raw[px] = r;
                raw[px + 1] = g;
                raw[px + 2] = b;
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }

            compressed = ms.ToArray();
        }

        using var fs = File.Create(filePath);
        // PNG signature
        fs.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        // IHDR
        var ihdr = new byte[13];
        WriteBigEndianInt32(ihdr, 0, width);
        WriteBigEndianInt32(ihdr, 4, height);
        ihdr[8] = 8; // Bit depth
        ihdr[9] = 2; // Color type: RGB
        WriteChunk(fs, "IHDR", ihdr);
        WriteChunk(fs, "IDAT", compressed);
        WriteChunk(fs, "IEND", Array.Empty<byte>());
    }

    private static string ProviderCode(string provider) => provider.ToLowerInvariant() switch
    {
        "eporner" => "EP",
        "redtube" => "RT",
        "pornhub" => "PH",
        "hentai" => "HT",
        _ => "MS"
    };

    private static string ProviderDisplayLabel(string provider, bool disguise)
    {
        if (disguise)
        {
            return $"Archive-{ProviderCode(provider)}";
        }

        return provider.ToLowerInvariant() switch
        {
            "eporner" => "Eporner",
            "redtube" => "RedTube",
            "pornhub" => "Pornhub",
            "hentai" => "Hentai",
            _ => "Misc"
        };
    }

    private static void WriteBigEndianInt32(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)((value >> 24) & 0xFF);
        buf[offset + 1] = (byte)((value >> 16) & 0xFF);
        buf[offset + 2] = (byte)((value >> 8) & 0xFF);
        buf[offset + 3] = (byte)(value & 0xFF);
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var lenBytes = new byte[4];
        WriteBigEndianInt32(lenBytes, 0, data.Length);
        output.Write(lenBytes);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        if (data.Length > 0)
        {
            output.Write(data);
        }

        var crc = ComputeCrc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteBigEndianInt32(crcBytes, 0, unchecked((int)crc));
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in typeBytes)
        {
            crc = UpdateCrc(crc, b);
        }

        foreach (var b in data)
        {
            crc = UpdateCrc(crc, b);
        }

        return crc ^ 0xFFFFFFFF;
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (var i = 0; i < 8; i++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return crc;
    }
}
